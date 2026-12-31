using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ComputerUpdater;

internal sealed class InstallationUnknownException(Exception cause) :
    IOException("Lost contact with the installer. It may still be running. Check it and scan again before retrying.", cause);
internal sealed class RestartInitiatedException() : Exception("Windows is restarting.");
internal sealed class RestartBeforeInstallException() : Exception("Restart Windows before retrying this update.");
internal sealed class BatchSkippedException(string reason, bool voluntary = false) : Exception(reason)
{
    internal bool Voluntary { get; } = voluntary;
}
internal sealed class BatchInstallException(string details, string explanation) : InvalidOperationException(details)
{
    internal string Explanation { get; } = explanation;
}

// The plan permits exact machine offers, Windows Update identities and a fixed native WSL update.
// The launch arguments commit to a fixed set. A job can move to the end once,
// before dispatch only. No command can add a job or repeat an installation.
internal sealed class BatchSession(List<Entry> batch, bool probe = false) : IDisposable
{
    internal sealed record Job(string Package, string Version, string Update)
    {
        internal static Job From(Entry e) => e.UpdateId != "" ? new("", "", e.UpdateId) :
            new(e.Package, e.IsWsl && e.ManualVersion != "" ? e.ManualVersion : e.Target, "");
        internal bool IsWsl => Package == "Microsoft.WSL" && Update == "";
        internal bool Valid => this switch
        {
            { IsWsl: true } => System.Version.TryParse(Version, out _) &&
                Regex.IsMatch(Version, @"\A[0-9]{1,10}(?:\.[0-9]{1,10}){2,3}\z"),
            { Update: not "" } => Package == "" && Version == "" && Regex.IsMatch(Update, @"\A[\da-fA-F-]{36}\.[0-9]{1,10}\z") &&
                Guid.TryParseExact(Update[..36], "D", out _) && int.TryParse(Update[37..], out _),
            _ => Regex.IsMatch(Package, @"\A[A-Za-z0-9][A-Za-z0-9_+.-]{0,199}\z") && Package.Contains('.') &&
                Regex.IsMatch(Version, @"\A[A-Za-z0-9][A-Za-z0-9_+.-]{0,127}\z")
        };
    }
    sealed record Reply(string State, string Message = "", InstallProgress.Reading? Reading = null, int ProcessId = 0,
        string Explanation = "", bool Active = false);
    readonly Queue<Job> jobs = new(batch.Where(x => x.NeedsAdmin).Select(Job.From));
    readonly HashSet<Job> deferred = [];
    NamedPipeServerStream? server;
    Process? worker;
    string? unavailable;
    bool approvalDeclined;
    internal int WorkerId => worker?.Id ?? 0;
    internal Func<ProcessStartInfo, Process?> Launch { get; init; } = Process.Start;

    static string PipeName(Guid id) => $"ComputerUpdater-{id:N}";
    static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    static async Task Send(Stream pipe, byte[] data)
    {
        await pipe.WriteAsync(BitConverter.GetBytes(data.Length));
        await pipe.WriteAsync(data);
    }

    static async Task<byte[]> Read(Stream pipe, CancellationToken token = default)
    {
        byte[] prefix = new byte[4];
        await pipe.ReadExactlyAsync(prefix, token);
        int size = BitConverter.ToInt32(prefix);
        if (size is < 1 or > 1048576) throw new InvalidDataException("Invalid batch message size.");
        var data = new byte[size];
        await pipe.ReadExactlyAsync(data, token);
        return data;
    }

    async Task Start()
    {
        var plan = JsonSerializer.SerializeToUtf8Bytes(jobs.ToArray());
        if (plan.Length > 1048576 || jobs.Any(x => !x.Valid) || jobs.Distinct().Count() != jobs.Count)
            throw new InvalidOperationException("Invalid or duplicate administrator update. Scan again.");
        var name = Guid.NewGuid();
        var acl = new PipeSecurity();
        using var current = WindowsIdentity.GetCurrent();
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(current.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        server = NamedPipeServerStreamAcl.Create(PipeName(name), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 16384, 16384, acl);
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true,
            WorkingDirectory = Environment.SystemDirectory,
            ArgumentList = { probe ? "--batch-probe" : "--batch-worker", Environment.ProcessId.ToString(), name.ToString("N"), Digest(plan) }
        };
        if (!probe) info.Verb = "runas";
        var launched = await Task.Run(() => Launch(info)) ?? throw new IOException("Could not launch the update helper.");
        if (server == null) { launched.Dispose(); throw new OperationCanceledException(); }
        worker = launched;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await server.WaitForConnectionAsync(timeout.Token);
        if (!GetNamedPipeClientProcessId(server.SafePipeHandle, out var client) || client != worker.Id || worker.HasExited)
            throw new IOException("Unexpected update helper.");
        await Send(server, plan);
    }

    internal bool Available(Entry entry) => !entry.NeedsAdmin || unavailable == null;

    internal async Task Skip(Entry entry, bool retryLater = false)
    {
        if (!entry.NeedsAdmin || unavailable != null) return;
        if (!jobs.TryPeek(out var job) || job != Job.From(entry)) throw new InvalidOperationException("Unexpected update order.");
        if (retryLater && !CanDefer(job, deferred)) throw new InvalidOperationException("Invalid update deferral.");
        if (server != null)
        {
            try { await server.WriteAsync(new byte[] { retryLater ? (byte)2 : (byte)0 }); }
            catch (IOException)
            {
                unavailable = "Administrator helper disconnected. Retry the remaining updates.";
                Dispose();
            }
        }
        jobs.Dequeue();
        if (retryLater) jobs.Enqueue(job);
        if (jobs.Count == 0) Dispose();
    }

    internal async Task<bool> Install(Entry entry, InstallProgress progress)
    {
        if (!entry.NeedsAdmin)
        {
            if (batch.Count > 1 && entry.InstallScope != "user")
                throw new BatchSkippedException("WinGet could not confirm an unambiguous scope. Scan again or update individually.");
            if (probe) throw new InvalidOperationException("Probe cannot install apps.");
            return await Scanner.Install(entry, progress);
        }
        if (unavailable != null) throw new BatchSkippedException(unavailable, approvalDeclined);
        if (!jobs.TryPeek(out var job) || job != Job.From(entry)) throw new InvalidOperationException("Unexpected update order.");
        Reply result;
        bool dispatching = false;
        try
        {
            if (server == null)
            {
                progress.Stage = "Requesting admin access";
                await Start();
            }
            progress.ProcessId = WorkerId;
            progress.Stage = "Checking approved updates";
            dispatching = true;
            await server!.WriteAsync(new byte[] { 1 });
            do
            {
                result = JsonSerializer.Deserialize<Reply>(await Read(server)) ?? throw new IOException("Invalid helper response.");
                if (result.Reading != null) progress.Receive(result.Reading);
                if (result.Active) progress.Activity.Signal();
                if (result.ProcessId > 0) progress.ProcessId = result.ProcessId;
            } while (result.State == "progress");
        }
        catch (Win32Exception ex) when (!dispatching && ex.NativeErrorCode == 1223)
        {
            unavailable = "Administrator approval was canceled. No more requests will be made for this batch.";
            approvalDeclined = true;
            Dispose();
            throw new BatchSkippedException(unavailable, voluntary: true);
        }
        catch (Exception ex)
        {
            unavailable = "Administrator helper unavailable. Scan again before retrying.";
            Dispose();
            if (dispatching) throw new InstallationUnknownException(ex);
            throw new IOException(unavailable + " " + ex.Message, ex);
        }
        jobs.Dequeue();
        if (jobs.Count == 0 || result.State is "initiated" or "blocked") Dispose();
        return result.State switch
        {
            "ok" => false,
            "restart" => true,
            "initiated" => throw new RestartInitiatedException(),
            "skipped" => throw new BatchSkippedException(result.Message),
            "declined" => throw new BatchSkippedException(result.Message, voluntary: true),
            "blocked" => throw new RestartBeforeInstallException(),
            "error" when result.Explanation.Length > 0 => throw new BatchInstallException(result.Message, result.Explanation),
            _ => throw new InvalidOperationException(result.Message)
        };
    }

    public void Dispose()
    {
        server?.Dispose();
        worker?.Dispose();
        server = null;
        worker = null;
    }

    internal static bool CanDefer(Job job, HashSet<Job> moved) => job.Update == "" && moved.Add(job);

    internal static async Task<int> Worker(string[] args)
    {
        try
        {
            if (args.Length != 4 || !int.TryParse(args[1], out int pid) || !Guid.TryParseExact(args[2], "N", out var name)) return 1;
            bool simulate = args[0] == "--batch-probe";
            using var identity = WindowsIdentity.GetCurrent();
            if (!simulate && !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            using var parent = Process.GetProcessById(pid);
            using var pipe = new NamedPipeClientStream(".", PipeName(name), PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(15000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint host) || host != pid || parent.HasExited ||
                !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return 1;
            using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var plan = await Read(pipe, handshake.Token);
            if (Digest(plan) != args[3]) return 1;
            var approved = JsonSerializer.Deserialize<Job[]>(plan);
            if (approved == null || approved.Any(x => !x.Valid) || approved.Distinct().Count() != approved.Length) return 1;

            Task Report(Reply message) => Send(pipe, JsonSerializer.SerializeToUtf8Bytes(message));
            List<Entry>? offers = null;
            string? winget = null, catalogError = null;
            var pending = new Queue<Job>(approved);
            var moved = new HashSet<Job>();
            while (pending.TryDequeue(out var job))
            {
                // The user may still be deciding whether to stop. Pipe closure ends the wait
                // on cancellation, normal disposal or parent exit. No new jobs can be added.
                byte[] step = new byte[1];
                await pipe.ReadExactlyAsync(step);
                if (parent.HasExited) return 1;
                if (step[0] == 0) continue;
                if (step[0] == 2 && CanDefer(job, moved))
                {
                    pending.Enqueue(job);
                    continue;
                }
                if (step[0] != 1) return 1;
                Reply result;
                try
                {
                    var progress = new InstallProgress();
                    Task<bool> task;
                    if (simulate)
                    {
                        await Report(new("progress", Reading: new("Installing", .5), Active: true));
                        if (job.Package == "Fixture.Disconnect") return 1;
                        if (job.Package == "Fixture.Decline") throw new BatchSkippedException("Terms declined", voluntary: true);
                        if (job.Package == "Fixture.Fail") throw new InvalidOperationException("Simulated failure");
                        task = Task.FromResult(job.Package == "Fixture.Restart");
                    }
                    else if (job.IsWsl)
                    {
                        // WinGet can report WSL as per-user even though its installer
                        // requires elevation. Never pass plan data as WSL arguments.
                        await Report(new("progress", Reading: new("Checking installed WSL version")));
                        string installed;
                        try { installed = await Scanner.WslVersion(); }
                        catch (Exception) { installed = ""; }
                        Scanner.CheckWslOffer(job, installed);
                        await Report(new("progress", Reading: new("Updating WSL")));
                        task = Scanner.UpdateWsl(job, progress);
                    }
                    else if (job.Update != "")
                    {
                        progress.Stage = "Windows Update";
                        task = Task.Run(() => WindowsUpdates.Install(job.Update, progress) switch
                        {
                            0 => false,
                            3010 => true,
                            _ => throw new InvalidOperationException("Windows installation canceled or failed.")
                        });
                    }
                    else
                    {
                        if (offers == null && catalogError == null)
                        {
                            try
                            {
                                winget = MachineWinget.Resolve();
                                offers = await Scanner.ScopedOffers("machine", winget);
                            }
                            catch (Exception ex) { catalogError = ex.Message; }
                        }
                        if (catalogError != null)
                            throw new BatchSkippedException("Could not verify machine offers. Check WinGet and its source agreements in the administrator account. " + catalogError);
                        // The owner may have stopped waiting during the catalog lookup.
                        await Report(new("progress", Reading: new("Preparing update")));
                        var app = offers?.SingleOrDefault(x => x.Package == job.Package && x.Target == job.Version)
                            ?? throw new BatchSkippedException("This machine upgrade is no longer offered. Scan again.");
                        app.InstallScope = "machine";
                        task = Scanner.Install(app, progress, winget);
                    }
                    var meter = new InstallMeter();
                    InstallProgress.Reading? sent = null;
                    while (!task.IsCompleted)
                    {
                        // Only the elevated helper may be able to read the installer
                        // counters. Send a pulse when activity actually changes.
                        var windows = InstallerWindows.Inspect(progress.ProcessId,
                            job.Update == "" ? progress.Activity.Probe(progress.Elapsed.Elapsed) : null);
                        var sample = meter.Sample(progress.Latest, windows) with { Minimized = windows.Minimized };
                        var active = progress.Activity.TakeActivity();
                        if (sent != sample || active)
                        {
                            try { await Report(new("progress", Reading: sample, ProcessId: progress.ProcessId, Active: active)); }
                            catch (IOException) { await task; return 1; }
                            sent = sample;
                        }
                        await Task.WhenAny(task, Task.Delay(200));
                    }
                    result = new(await task ? "restart" : "ok");
                }
                catch (BatchSkippedException ex) { result = new(ex.Voluntary ? "declined" : "skipped", ex.Message); }
                catch (RestartInitiatedException) { result = new("initiated"); }
                catch (RestartBeforeInstallException) { result = new("blocked"); }
                catch (Exception ex)
                {
                    // Only the helper may have access to the installing account's diagnostics.
                    // Send a fixed explanation, never the log text.
                    var entry = new Entry { Package = job.Package, Target = job.Version, UpdateId = job.Update,
                        Group = job.IsWsl ? "Applications" : "" };
                    var explanation = simulate ? UpdateErrors.Describe(entry, ex.Message, "is currently running") :
                        UpdateErrors.Explain(entry, ex.Message);
                    result = new("error", ex.Message, Explanation: explanation);
                }
                await Report(result);
                if (result.State is "initiated" or "blocked") break;
            }
            return 0;
        }
        catch (Exception) { return 1; } // A disconnected owner cannot authorize another item.
    }

    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
