// Separate test binary. The real shell launch and install functions are compiled out.
#define STARTUP_TEST
#include "../../bootstrap/host.cpp"
#include "../../bootstrap/setup.cpp"
#include <cstdio>
#include <cassert>

namespace {
int choice = IDCANCEL, prompts = 0, installations = 0, reopened = 0;
int testChoice()
{
    ++prompts;
    return prompts == 1 ? choice : IDCANCEL;
}
DWORD install(const wstring& path)
{
    ++installations;
    // The verified file cannot be modified or replaced during setup.
    HANDLE h = CreateFileW(path.c_str(), GENERIC_WRITE | DELETE, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
    assert(h == INVALID_HANDLE_VALUE && GetLastError() == ERROR_SHARING_VIOLATION);
    return 0;
}
bool reopen(const wstring&) { ++reopened; return true; }
}

int wmain(int argc, wchar_t** argv)
{
    assert(userLaunch(1, nullptr) && userLaunch(2, L"--runtime-installed"));
    for (auto arg : {L"--batch-worker", L"--batch-probe", L"--check", L"--test", L"--capture"})
        assert(!userLaunch(2, arg) && !userLaunch(5, arg));
    assert(classify(3010) == Result::Restart && classify(1641) == Result::Restart);
    assert(classify(0x80070642) == Result::Canceled && classify(0x80070652) == Result::Busy);
    assert(classify(1223) == Result::Canceled && classify(1602) == Result::Canceled);
    assert(classify(1618) == Result::Busy && classify(1603) == Result::Error);
    assert(setupCode(1603) == L"1603" && setupCode(0x80070643) == L"0x80070643");
    assert(classify(0) == Result::Open && classify(1638) == Result::Open);
    if (argc == 4 && (wcscmp(argv[1], L"--missing-test") == 0 || wcscmp(argv[1], L"--core-only-test") == 0))
    {
        const wchar_t* cli[] = {argv[2], nullptr};
        auto offset = _wtoi64(argv[3]);
        Staging temp;
        assert(temp.create());
        auto result = runBundle(argv[2], temp.folder, offset, 1, cli);
        assert(result == static_cast<int>(FrameworkMissingFailure));
        auto base = temp.folder + L"\\host";
        auto fxr = base + L"\\fxr";
        auto version = fxr + L"\\11.0.0";
        assert(CreateDirectoryW(base.c_str(), nullptr) && CreateDirectoryW(fxr.c_str(), nullptr) && CreateDirectoryW(version.c_str(), nullptr));
        auto host = version + L"\\hostfxr.dll";
        auto machine = runtimeRoot();
        get_hostfxr_parameters options{sizeof(options), nullptr, machine.c_str()};
        wchar_t systemHost[1024]{};
        size_t length = _countof(systemHost);
        assert(get_hostfxr_path(systemHost, &length, &options) == 0);
        assert(CopyFileW(systemHost, host.c_str(), TRUE));
        bool coreOnly = wcscmp(argv[1], L"--core-only-test") == 0;
        auto shared = temp.folder + L"\\shared";
        auto core = shared + L"\\Microsoft.NETCore.App";
        auto patch = core + L"\\11.0.0";
        auto deps = patch + L"\\Microsoft.NETCore.App.deps.json";
        if (coreOnly)
        {
            assert(CreateDirectoryW(shared.c_str(), nullptr) && CreateDirectoryW(core.c_str(), nullptr) && CreateDirectoryW(patch.c_str(), nullptr));
            File marker;
            marker.handle = CreateFileW(deps.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
            assert(marker.handle != INVALID_HANDLE_VALUE);
        }
        result = runBundle(argv[2], temp.folder, offset, 1, cli);
        if (coreOnly)
        {
            DeleteFileW(deps.c_str());
            RemoveDirectoryW(patch.c_str());
            RemoveDirectoryW(core.c_str());
            RemoveDirectoryW(shared.c_str());
        }
        printf("Host response without Desktop Runtime: 0x%08x\n", result);
        FreeLibrary(GetModuleHandleW(host.c_str()));
        DeleteFileW(host.c_str());
        RemoveDirectoryW(version.c_str());
        RemoveDirectoryW(fxr.c_str());
        RemoveDirectoryW(base.c_str());
        assert(result == static_cast<int>(FrameworkMissingFailure));
        return 0;
    }
    Staging scratch;
    assert(scratch.create());
    File invalid;
    assert(CopyFileW(argv[0], scratch.path.c_str(), TRUE) && !verified(scratch.path, invalid));
    assert(setupRuntime(L"fixture", true) == 0);
    assert(prompts == 1 && installations == 0 && reopened == 0);
    assert(setupRuntime(L"fixture", false) == 0);
    assert(prompts == 2 && installations == 0 && reopened == 0);
    puts("Consent declined, diagnostic exclusion, invalid file, recheck and exit codes passed.");
    if (argc == 2 && wcscmp(argv[1], L"--download-test") == 0)
    {
        prompts = 0;
        choice = installButton;
        int result = setupRuntime(L"fixture", true);
        if (result) { printf("Setup fixture failed: %d\n", result); return 1; }
        assert(installations == 1 && reopened == 1 && prompts == 1);
        puts("Live Microsoft download, pinned digest, signature, lock and simulated install/relaunch passed.");
    }
    return 0;
}
