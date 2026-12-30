#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <objbase.h>
#include <shellapi.h>
#include <commctrl.h>
#include <winhttp.h>
#include <wintrust.h>
#include <softpub.h>
#include <bcrypt.h>
#include <atomic>
#include <cwchar>
#include <memory>
#include <string>
#include <thread>
#include <vector>

using std::wstring;
namespace {
constexpr wchar_t title[] = L"Cereal PC Updater";
constexpr wchar_t page[] = L"https://dotnet.microsoft.com/en-us/download/dotnet/11.0";
constexpr wchar_t runtime[] = L"Microsoft .NET Desktop Runtime 11.0.1 (x64)";
// Release pin. Update URL, identity, size and SHA-256 together after checking Microsoft's signature.
constexpr wchar_t resource[] = L"/dotnet/WindowsDesktop/11.0.1/windowsdesktop-runtime-11.0.1-win-x64.exe";
constexpr DWORD bytesExpected = 62426352;
constexpr BYTE expected[] = {
    0x65,0xe4,0xfc,0x87,0x30,0xd6,0x74,0x6e,0xaa,0xb5,0xa3,0x0b,0xf7,0xd1,0x06,0x96,
    0xc5,0x4c,0x1c,0xd8,0x95,0x78,0xa4,0x39,0x4d,0x0b,0xea,0xc7,0x91,0xa0,0xd3,0x67
};

struct File {
    HANDLE handle = INVALID_HANDLE_VALUE;
    ~File() { if (handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
    File() = default;
    File(const File&) = delete;
    File& operator=(const File&) = delete;
};

struct Staging {
    wstring folder, path;
    File lock;
    bool create()
    {
        wchar_t temp[MAX_PATH]{}, id[40]{};
        GUID guid{};
        DWORD n = GetTempPathW(MAX_PATH, temp);
        if (!n || n > MAX_PATH - 80 || FAILED(CoCreateGuid(&guid)) || !StringFromGUID2(guid, id, _countof(id))) return false;
        folder = wstring(temp) + L"ComputerUpdater-" + id;
        if (!CreateDirectoryW(folder.c_str(), nullptr)) { folder.clear(); return false; }
        lock.handle = CreateFileW(folder.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE,
            nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        FILE_ATTRIBUTE_TAG_INFO info{};
        if (lock.handle == INVALID_HANDLE_VALUE ||
            !GetFileInformationByHandleEx(lock.handle, FileAttributeTagInfo, &info, sizeof(info)) ||
            (info.FileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
        path = folder + L"\\windowsdesktop-runtime.exe";
        return true;
    }
    ~Staging()
    {
        if (!path.empty()) DeleteFileW(path.c_str());
        if (lock.handle != INVALID_HANDLE_VALUE) { CloseHandle(lock.handle); lock.handle = INVALID_HANDLE_VALUE; }
        if (!folder.empty()) RemoveDirectoryW(folder.c_str());
    }
};

struct Progress {
    std::atomic_bool canceled{false};
    std::atomic_int percent{0};
    std::atomic_bool verifying{false};
    std::atomic_bool finished{false};
    bool dismissing = false;
};

using Internet = std::unique_ptr<void, decltype(&WinHttpCloseHandle)>;
bool download(const wstring& path, Progress& progress)
{
    Internet session(WinHttpOpen(L"Cereal PC Updater", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, nullptr, nullptr, 0), WinHttpCloseHandle);
    if (!session || !WinHttpSetTimeouts(session.get(), 10000, 10000, 15000, 20000)) return false;
    Internet server(WinHttpConnect(session.get(), L"builds.dotnet.microsoft.com", INTERNET_DEFAULT_HTTPS_PORT, 0), WinHttpCloseHandle);
    if (!server) return false;
    Internet request(WinHttpOpenRequest(server.get(), L"GET", resource, nullptr, nullptr, nullptr, WINHTTP_FLAG_SECURE), WinHttpCloseHandle);
    DWORD policy = WINHTTP_OPTION_REDIRECT_POLICY_NEVER;
    if (!request || !WinHttpSetOption(request.get(), WINHTTP_OPTION_REDIRECT_POLICY, &policy, sizeof(policy)) ||
        progress.canceled || !WinHttpSendRequest(request.get(), nullptr, 0, nullptr, 0, 0, 0) ||
        !WinHttpReceiveResponse(request.get(), nullptr)) return false;
    DWORD status = 0, size = sizeof(status);
    if (!WinHttpQueryHeaders(request.get(), WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
        nullptr, &status, &size, nullptr) || status != 200) return false;
    File out;
    out.handle = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (out.handle == INVALID_HANDLE_VALUE) return false;
    BYTE buffer[65536];
    DWORD total = 0, received = 0, written = 0;
    while (!progress.canceled)
    {
        if (!WinHttpReadData(request.get(), buffer, sizeof(buffer), &received)) return false;
        if (!received) return total == bytesExpected;
        if (received > bytesExpected - total || !WriteFile(out.handle, buffer, received, &written, nullptr) ||
            written != received) return false;
        total += received;
        progress.percent = static_cast<int>(100ull * total / bytesExpected);
    }
    return false;
}

bool pinned(HANDLE file)
{
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file, &size) || size.QuadPart != bytesExpected) return false;
    BCRYPT_HASH_HANDLE hash{};
    if (!BCRYPT_SUCCESS(BCryptCreateHash(BCRYPT_SHA256_ALG_HANDLE, &hash, nullptr, 0, nullptr, 0, 0))) return false;
    BYTE buffer[65536], digest[sizeof(expected)]{};
    DWORD received = 0;
    bool ok = false;
    while (ReadFile(file, buffer, sizeof(buffer), &received, nullptr))
    {
        if (!received)
        {
            ok = BCRYPT_SUCCESS(BCryptFinishHash(hash, digest, sizeof(digest), 0)) && !memcmp(expected, digest, sizeof(expected));
            break;
        }
        if (!BCRYPT_SUCCESS(BCryptHashData(hash, buffer, received, 0))) break;
    }
    BCryptDestroyHash(hash);
    return ok;
}

bool verified(const wstring& path, File& file)
{
    // Deny write and delete sharing from the first verification read through installer exit.
    file.handle = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (file.handle == INVALID_HANDLE_VALUE || !pinned(file.handle)) return false;
    if (!SetFilePointerEx(file.handle, {}, nullptr, FILE_BEGIN)) return false;
    WINTRUST_FILE_INFO info{};
    info.cbStruct = sizeof(info);
    info.pcwszFilePath = path.c_str();
    info.hFile = file.handle;
    GUID policy = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    WINTRUST_DATA data{};
    data.cbStruct = sizeof(data);
    data.dwUIChoice = WTD_UI_NONE;
    data.fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN;
    data.dwUnionChoice = WTD_CHOICE_FILE;
    data.pFile = &info;
    data.dwStateAction = WTD_STATEACTION_VERIFY;
    data.dwProvFlags = WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT;
    bool microsoft = false;
    if (WinVerifyTrust(nullptr, &policy, &data) == ERROR_SUCCESS)
    {
        auto provider = WTHelperProvDataFromStateData(data.hWVTStateData);
        auto signer = provider ? WTHelperGetProvSignerFromChain(provider, 0, FALSE, 0) : nullptr;
        auto cert = signer ? WTHelperGetProvCertFromChain(signer, 0) : nullptr;
        wchar_t organization[128]{};
        char oid[] = szOID_ORGANIZATION_NAME;
        if (cert && cert->pCert && CertGetNameStringW(cert->pCert, CERT_NAME_ATTR_TYPE, 0, oid, organization, _countof(organization)))
            microsoft = wcscmp(organization, L"Microsoft Corporation") == 0;
    }
    data.dwStateAction = WTD_STATEACTION_CLOSE;
    WinVerifyTrust(nullptr, &policy, &data);
    return microsoft;
}

enum class Result { Open, Restart, Canceled, Busy, Error };
wstring setupCode(DWORD code)
{
    if ((code & 0x80000000u) == 0) return std::to_wstring(code);
    wchar_t text[11]{};
    swprintf_s(text, L"0x%08lX", code);
    return text;
}

Result classify(DWORD code)
{
    if ((code & 0xffff0000u) == 0x80070000u) code = HRESULT_CODE(code);
    switch (code)
    {
        case 0: case ERROR_PRODUCT_VERSION: return Result::Open; // Re-resolve in a fresh host.
        case ERROR_SUCCESS_REBOOT_REQUIRED: case ERROR_SUCCESS_REBOOT_INITIATED: return Result::Restart;
        case ERROR_CANCELLED: case ERROR_INSTALL_USEREXIT: return Result::Canceled;
        case ERROR_INSTALL_ALREADY_RUNNING: return Result::Busy;
        default: return Result::Error;
    }
}

constexpr int installButton = 101, manualButton = 102;
#ifdef STARTUP_TEST
int testChoice();
DWORD install(const wstring&);
bool reopen(const wstring&);
#endif

HRESULT CALLBACK shield(HWND window, UINT event, WPARAM, LPARAM, LONG_PTR)
{
#ifdef STARTUP_TEST
    if (event == TDN_CREATED) PostMessageW(window, TDM_CLICK_BUTTON, testChoice(), 0);
#endif
    if (event == TDN_CREATED && GetDlgItem(window, installButton)) SendMessageW(window, TDM_SET_BUTTON_ELEVATION_REQUIRED_STATE, installButton, TRUE);
    return S_OK;
}

int ask(const wchar_t* heading, const wstring& description, const wchar_t* action)
{
    TASKDIALOG_BUTTON buttons[] = {{installButton, action}, {manualButton, L"Microsoft download page"}};
    TASKDIALOGCONFIG dialog{};
    dialog.cbSize = sizeof(dialog);
    dialog.pszWindowTitle = title;
    dialog.pszMainInstruction = heading;
    dialog.pszContent = description.c_str();
    dialog.pszMainIcon = TD_INFORMATION_ICON;
    dialog.dwCommonButtons = TDCBF_CANCEL_BUTTON;
    dialog.nDefaultButton = IDCANCEL;
    dialog.pButtons = action ? buttons : buttons + 1;
    dialog.cButtons = action ? 2 : 1;
    dialog.pfCallback = shield;
    dialog.cxWidth = 292;
    int answer = IDCANCEL;
    if (FAILED(TaskDialogIndirect(&dialog, &answer, nullptr, nullptr)))
    {
        MessageBoxW(nullptr, L"Please install the x64 .NET 11 Desktop Runtime from dotnet.microsoft.com, then reopen Cereal PC Updater.", title, MB_ICONINFORMATION);
        return IDCANCEL;
    }
    return answer;
}

HRESULT CALLBACK report(HWND window, UINT event, WPARAM button, LPARAM, LONG_PTR param)
{
    auto& progress = *reinterpret_cast<Progress*>(param);
    if (event == TDN_TIMER)
    {
        if (progress.finished)
        {
            progress.dismissing = true;
            SendMessageW(window, TDM_ENABLE_BUTTON, IDCANCEL, TRUE);
            SendMessageW(window, TDM_CLICK_BUTTON, IDCANCEL, 0);
        }
        else if (!progress.canceled)
        {
            int value = progress.percent;
            SendMessageW(window, TDM_SET_PROGRESS_BAR_POS, value, 0);
            wstring line = progress.verifying ? L"Checking the file and Microsoft signature…" :
                L"Downloading from Microsoft  ·  " + std::to_wstring(value) + L"%";
            SendMessageW(window, TDM_SET_ELEMENT_TEXT, TDE_CONTENT, reinterpret_cast<LPARAM>(line.c_str()));
        }
    }
    if (event == TDN_BUTTON_CLICKED && !progress.dismissing)
    {
        progress.canceled = true;
        SendMessageW(window, TDM_ENABLE_BUTTON, button, FALSE);
        SendMessageW(window, TDM_SET_ELEMENT_TEXT, TDE_CONTENT, reinterpret_cast<LPARAM>(L"Canceling…"));
        return S_FALSE;
    }
    return S_OK;
}

enum class Fetch { Ready, Canceled, Network, Trust };
Fetch prepare(const wstring& path, File& file)
{
    Progress progress;
    TASKDIALOGCONFIG dialog{};
    dialog.cbSize = sizeof(dialog);
    dialog.pszWindowTitle = title;
    dialog.pszMainInstruction = runtime;
    dialog.pszContent = L"Connecting to Microsoft…";
    dialog.dwFlags = TDF_SHOW_PROGRESS_BAR | TDF_CALLBACK_TIMER;
    dialog.dwCommonButtons = TDCBF_CANCEL_BUTTON;
    dialog.cxWidth = 260;
    dialog.pfCallback = report;
    dialog.lpCallbackData = reinterpret_cast<LONG_PTR>(&progress);
    Fetch result = Fetch::Network;
    std::thread worker([&] {
        if (download(path, progress) && !progress.canceled)
        {
            progress.verifying = true;
            result = verified(path, file) ? Fetch::Ready : Fetch::Trust;
        }
        progress.finished = true;
    });
    if (FAILED(TaskDialogIndirect(&dialog, nullptr, nullptr, nullptr))) progress.canceled = true;
    worker.join();
    return progress.canceled ? Fetch::Canceled : result;
}

#ifndef STARTUP_TEST
DWORD install(const wstring& path)
{
    // The Microsoft installer handles its own elevation. The updater remains a normal user process.
    SHELLEXECUTEINFOW launch{};
    launch.cbSize = sizeof(launch);
    launch.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
    launch.lpFile = path.c_str();
    launch.lpVerb = L"open";
    launch.lpParameters = L"/install /passive /norestart";
    launch.nShow = SW_SHOWNORMAL;
    if (!ShellExecuteExW(&launch)) return GetLastError();
    if (!launch.hProcess) return ERROR_INSTALL_FAILURE;
    File process;
    process.handle = launch.hProcess;
    DWORD code = ERROR_INSTALL_FAILURE;
    if (WaitForSingleObject(process.handle, INFINITE) == WAIT_OBJECT_0)
        GetExitCodeProcess(process.handle, &code);
    return code;
}

bool reopen(const wstring& self)
{
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION child{};
    wstring command = L"\"" + self + L"\" --runtime-installed";
    if (!CreateProcessW(self.c_str(), command.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &child))
        return false;
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    return true;
}
#endif
}

int setupRuntime(const wstring& self, bool allowInstall)
{
    const wchar_t* heading = L"Install .NET to open Cereal PC Updater?";
    wstring details = wstring(runtime) + L" is missing.\n\nDownload about 60 MiB from Microsoft and install it for all users? "
        L"Windows may ask for administrator approval. The runtime stays installed for other apps.\n\n"
        L"Cereal PC Updater will open after setup. It won’t restart Windows.\n\n"
        L"By continuing, you accept that you are solely responsible for changes this app makes to your PC, including this setup.";
    if (!allowInstall)
    {
        heading = L"Windows still can’t find the desktop runtime";
        details = L"Restart Windows or repair the x64 .NET 11 Desktop Runtime, then open Cereal PC Updater again.";
    }
    for (bool first = true; ; first = false)
    {
        int choice = ask(heading, details, !allowInstall ? nullptr : first ? L"Download and install" : L"Retry");
#ifndef STARTUP_TEST
        if (choice == manualButton) ShellExecuteW(nullptr, L"open", page, nullptr, nullptr, SW_SHOWNORMAL);
#endif
        if (choice != installButton || !allowInstall) return 0;

        Staging stage;
        File locked;
        if (!stage.create())
        {
            heading = L"Couldn’t prepare a secure download folder";
            details = L"Check the Windows temporary folder or use Microsoft’s download page.";
            continue;
        }
        const auto fetch = prepare(stage.path, locked);
        if (fetch == Fetch::Canceled) return 0;
        if (fetch != Fetch::Ready)
        {
#ifdef STARTUP_TEST
            return fetch == Fetch::Trust ? 200 : 201;
#endif
            heading = fetch == Fetch::Trust ? L"The installer could not be verified" : L"Couldn’t download the runtime";
            details = L"No installer was started. Check your connection and try again, or download the x64 .NET 11 Desktop Runtime from Microsoft.";
            continue;
        }
        const DWORD code = install(stage.path);
        switch (classify(code))
        {
            case Result::Canceled: return 0;
            case Result::Restart:
                MessageBoxW(nullptr, L"Windows needs to restart to finish setup. Reopen Cereal PC Updater after restarting.",
                    title, MB_ICONINFORMATION);
                return 0;
            case Result::Open:
                if (reopen(self)) return 0;
                MessageBoxW(nullptr, L"Setup finished. Open Cereal PC Updater again.", title, MB_ICONINFORMATION);
                return 1;
            case Result::Busy:
                heading = L"Another installation is in progress";
                details = L"Wait for it to finish before trying again.";
                break;
            default:
                heading = L"Microsoft setup did not finish";
                details = L"Setup returned code " + setupCode(code) + L". Retry or install the x64 .NET 11 Desktop Runtime from Microsoft.";
                break;
        }
    }
}
