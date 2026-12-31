using System.Windows;
using System.IO;
namespace ComputerUpdater;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args is ["--batch-worker" or "--batch-probe", ..])
                return BatchSession.Worker(args).GetAwaiter().GetResult();
            if (args is ["--check"])
            {
                if (!UserAgreement.Accepted(UserAgreement.FilePath))
                {
                    File.WriteAllText("scan.local.txt", "Open Cereal PC Updater and accept the user agreement before running a scan.");
                    return 1;
                }
                var items = Scanner.Local().GetAwaiter().GetResult();
                Scanner.Merge(items, Scanner.Catalog().GetAwaiter().GetResult());
                var issues = Scanner.Publishers(items).GetAwaiter().GetResult();
                File.WriteAllLines("scan.local.txt", new[] { $"{items.Count} records, {items.Count(x => x.Automatic)} upgrades" }
                    .Concat(items.Where(x => x.PublisherVersion != "").Select(x => x.Name + " " + x.PublisherVersion)).Concat(issues));
                var updates = WindowsUpdates.Combine(WindowsUpdates.Search(""), WindowsUpdates.Search);
                File.AppendAllText("scan.local.txt", $"{updates.Updates.Count} Windows updates{(updates.OptionalProblem == "" ? "" : ", optional check failed: " + updates.OptionalProblem)}\n");
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                KbArticles.Describe(items.Concat(updates.Updates).ToList(), Task.Run(WindowsUpdates.History), limit.Token).GetAwaiter().GetResult();
                File.AppendAllLines("scan.local.txt", items.Concat(updates.Updates).Where(x => KbArticles.Number(x) != "").Select(x => $"{KbArticles.Number(x)}   {x.Name}   {x.Help}"));
                return 0;
            }
            return new Application().Run(new MainWindow(args.Contains("--capture") || args.Contains("--test"), args.Contains("--test")));
        }
        catch (Exception ex)
        {
            if (args.Contains("--check")) File.AppendAllText("scan.local.txt", ex.ToString());
            else MessageBox.Show(ex.Message, "Cereal PC Updater");
            return 1;
        }
    }
}
