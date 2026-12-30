#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <objbase.h>
#include <shellapi.h>
#include <hostfxr.h>
#include <host_error_codes.h>
#include <nethost.h>
#include <string>
#include <vector>

#pragma comment(linker, "\"/manifestdependency:type='win32' name='Microsoft.Windows.Common-Controls' version='6.0.0.0' processorArchitecture='amd64' publicKeyToken='6595b64144ccf1df' language='*'\"")

using std::wstring;
int setupRuntime(const wstring& self, bool allowInstall);

// The SDK's GenerateBundle patches the offset before this .NET bundle marker.
// Use the host pack from the target SDK and test the published EXE on SDK changes.
static const volatile struct {
    int64_t offset;
    unsigned char marker[32];
} bundle = {0, {
    0x8b,0x12,0x02,0xb9,0x6a,0x61,0x20,0x38,0x72,0x7b,0x93,0x02,0x14,0xd7,0xa0,0x32,
    0x13,0xf5,0xb9,0xe6,0xef,0xae,0x33,0x18,0xee,0x3b,0x2d,0xce,0x24,0xb3,0x6a,0xae
}};

static wstring machineSetting(const wchar_t* key, const wchar_t* name, DWORD view)
{
    wchar_t value[1024]{};
    DWORD bytes = sizeof(value);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, key, name, view | RRF_RT_REG_SZ, nullptr, value, &bytes) != ERROR_SUCCESS)
        return {};
    wstring path(value);
    while (!path.empty() && path.back() == L'\\') path.pop_back();
    return path;
}

static wstring runtimeRoot()
{
    auto programs = machineSetting(L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion", L"ProgramFilesDir", RRF_SUBKEY_WOW6464KEY);
    if (programs.empty()) return {};
    auto root = machineSetting(L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64", L"InstallLocation", RRF_SUBKEY_WOW6432KEY);
    if (_wcsicmp(root.c_str(), (programs + L"\\dotnet").c_str()) != 0)
        root = programs + L"\\dotnet";
    return root;
}

static int runBundle(const wstring& self, const wstring& root, int64_t offset, int argc, const wchar_t** argv)
{
    if (root.empty() || !offset) return static_cast<int>(InvalidConfigFile);
    // Pass an explicit system root. Never probe PATH, the app directory or DOTNET_ROOT.
    get_hostfxr_parameters options{sizeof(options), nullptr, root.c_str()};
    wchar_t fxr[1024]{};
    size_t length = _countof(fxr);
    if (get_hostfxr_path(fxr, &length, &options) != 0) return static_cast<int>(FrameworkMissingFailure);
    const auto prefix = root + L"\\host\\fxr\\";
    if (_wcsnicmp(fxr, prefix.c_str(), prefix.size()) != 0) return static_cast<int>(CoreHostLibLoadFailure);
    if (wcstol(fxr + prefix.size(), nullptr, 10) < 11) return static_cast<int>(FrameworkMissingFailure);

    HMODULE library = LoadLibraryExW(fxr, nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!library) return static_cast<int>(CoreHostLibLoadFailure);
    auto start = reinterpret_cast<hostfxr_main_bundle_startupinfo_fn>(GetProcAddress(library, "hostfxr_main_bundle_startupinfo"));
    if (!start) return static_cast<int>(CoreHostEntryPointFailure);
    auto app = self.substr(0, self.find_last_of(L'\\') + 1) + L"CerealPCUpdater.dll";
    return start(argc, argv, self.c_str(), root.c_str(), app.c_str(), offset);
}

static bool interactiveUser()
{
    TOKEN_ELEVATION elevation{};
    DWORD bytes = 0, session = 0;
    USEROBJECTFLAGS flags{};
    return GetTokenInformation(GetCurrentProcessToken(), TokenElevation, &elevation, sizeof(elevation), &bytes)
        && !elevation.TokenIsElevated && ProcessIdToSessionId(GetCurrentProcessId(), &session) && session != 0
        && GetUserObjectInformationW(GetProcessWindowStation(), UOI_FLAGS, &flags, sizeof(flags), &bytes)
        && (flags.dwFlags & WSF_VISIBLE);
}

static bool userLaunch(int argc, const wchar_t* second)
{
    return argc == 1 || (argc == 2 && second && wcscmp(second, L"--runtime-installed") == 0);
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) return 1;
    wchar_t path[32768]{};
    auto count = GetModuleFileNameW(nullptr, path, _countof(path));
    if (!count || count >= _countof(path)) return 1;
    // This host also runs the elevated helper. Don't let user variables load other code into .NET.
    for (auto name : {L"DOTNET_STARTUP_HOOKS", L"DOTNET_ADDITIONAL_DEPS", L"DOTNET_SHARED_STORE",
        L"CORECLR_ENABLE_PROFILING", L"CORECLR_PROFILER", L"CORECLR_PROFILER_PATH", L"CORECLR_PROFILER_PATH_64",
        L"DOTNET_ENABLE_PROFILING", L"DOTNET_PROFILER", L"DOTNET_PROFILER_PATH", L"DOTNET_PROFILER_PATH_64"})
        SetEnvironmentVariableW(name, nullptr);
    int argc = 0;
    auto args = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!args) return 1;
    std::vector<const wchar_t*> argv(args, args + argc);
    const bool normal = userLaunch(argc, argc > 1 ? args[1] : nullptr);
    const bool postInstall = normal && argc == 2;
    if (postInstall) argv.resize(1);
    argv.push_back(nullptr);
    auto code = runBundle(path, runtimeRoot(), bundle.offset, postInstall ? 1 : argc, argv.data());
    LocalFree(args);
    if (code == static_cast<int>(FrameworkMissingFailure) && normal && interactiveUser())
    {
        auto com = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        auto result = setupRuntime(path, !postInstall);
        if (SUCCEEDED(com)) CoUninitialize();
        return result;
    }
    if (code < 0 && normal)
        MessageBoxW(nullptr, L"Could not start Cereal PC Updater. Check the machine-wide x64 .NET 11 Desktop Runtime and open the updater as a standard user.",
            L"Cereal PC Updater", MB_OK | MB_ICONERROR);
    return code;
}
