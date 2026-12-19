#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <winhttp.h>
#include <condition_variable>
#include <cstdio>
#include <deque>
#include <filesystem>
#include <mutex>
#include <string>
#include <thread>
#pragma comment(lib, "winhttp.lib")

namespace fs = std::filesystem;
struct Drop {
    fs::path path;
    long long ageUs;
};
std::mutex lockQueue;
std::condition_variable ready;
std::deque<Drop> drops;

std::string utf8(const std::wstring& value) {
    int n = WideCharToMultiByte(CP_UTF8, 0, value.c_str(), -1, nullptr, 0, nullptr, nullptr);
    if (!n) return {};
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, value.c_str(), -1, s.data(), n, nullptr, nullptr);
    s.pop_back();
    return s;
}

struct Internet {
    HINTERNET handle;
    ~Internet() { if (handle) WinHttpCloseHandle(handle); }
};

std::wstring host, headers = L"Content-Type: application/json\r\n";
INTERNET_PORT port;

std::wstring environment(const wchar_t* name) {
    wchar_t value[32768]{};
    auto count = GetEnvironmentVariableW(name, value, 32768);
    return count && count < 32768 ? value : L"";
}

DWORD post(std::string body) {
    Internet session{WinHttpOpen(L"VendorSync/1", WINHTTP_ACCESS_TYPE_NO_PROXY,
                                WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0)};
    if (!session.handle) return 0;
    WinHttpSetTimeouts(session.handle, 3000, 3000, 5000, 90000);
    Internet conn{WinHttpConnect(session.handle, host.c_str(), port, 0)};
    if (!conn.handle) return 0;
    Internet req{WinHttpOpenRequest(conn.handle, L"POST", L"/api/ingest-dossier", nullptr,
                                   WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, 0)};
    if (!req.handle) return 0;
    DWORD size = static_cast<DWORD>(body.size()), status = 0, len = sizeof(status);
    if (WinHttpSendRequest(req.handle, headers.c_str(), DWORD(-1),
                           body.data(), size, size, 0) && WinHttpReceiveResponse(req.handle, nullptr))
        WinHttpQueryHeaders(req.handle, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                            nullptr, &status, &len, nullptr);
    return status;
}

// Keep network and file-copy waits off the notification thread.
void deliver() {
    for (;;) {
        std::unique_lock<std::mutex> guard(lockQueue);
        ready.wait(guard, [] { return !drops.empty(); });
        Drop drop = drops.front();
        drops.pop_front();
        guard.unlock();
        auto name = utf8(drop.path.filename().wstring());
        // Windows basenames cannot contain quotes, backslashes or control characters.
        std::string body = "{\"filename\":\"" + name + "\",\"detection_us\":" +
            (drop.ageUs < 0 ? "null" : std::to_string(drop.ageUs)) + "}";
        DWORD status = 0;
        for (int i = 0; i < 300; ++i) {
            Sleep(100);
            HANDLE file = CreateFileW(drop.path.c_str(), GENERIC_READ, FILE_SHARE_READ,
                                      nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (file == INVALID_HANDLE_VALUE) continue;
            LARGE_INTEGER size{};
            bool complete = GetFileSizeEx(file, &size) && size.QuadPart > 0;
            CloseHandle(file);
            if (complete) {
                for (int attempt = 0; attempt < 3; ++attempt) {
                    status = post(body);
                    if (status && status < 500) break;
                    Sleep(500 * (attempt + 1));
                }
                break;
            }
        }
        std::printf("POST /api/ingest-dossier HTTP %lu %s\n", status, environment(L"VENDORSYNC_TEST_SMALL_BUFFER") == L"1" ? name.c_str() : "[private]");
    }
}

long long ticks(FILETIME ft) {
    return (static_cast<long long>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
}

void enqueue(const fs::path& path) {
    LARGE_INTEGER detected;
    QueryPerformanceCounter(&detected);
    FILETIME now;
    GetSystemTimePreciseAsFileTime(&now);
    auto ext = path.extension().wstring();
    WIN32_FILE_ATTRIBUTE_DATA attr{};
    if ((!_wcsicmp(ext.c_str(), L".json") || !_wcsicmp(ext.c_str(), L".pdf") || !_wcsicmp(ext.c_str(), L".csv")) &&
        GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &attr) &&
        !(attr.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) {
        // Creation time can predate a move. QPC provides independent drop-test timing.
        auto us = (ticks(now) - ticks(attr.ftCreationTime)) / 10;
        std::printf("DETECTED creation_to_notice_us=%lld qpc=%lld %s\n",
                    us, detected.QuadPart, environment(L"VENDORSYNC_TEST_SMALL_BUFFER") == L"1" ? utf8(path.filename().wstring()).c_str() : "[private]");
        std::lock_guard<std::mutex> guard(lockQueue);
        drops.push_back({path, us});
        ready.notify_one();
    }
}

void rescan(const fs::path& dir) {
    std::error_code ec;
    for (fs::directory_iterator it(dir, ec), end; !ec && it != end; it.increment(ec))
        enqueue(it->path());
}

int wmain() {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    wchar_t exe[32768];
    if (!GetModuleFileNameW(nullptr, exe, 32768)) return 1;
    auto root = fs::path(exe).parent_path().parent_path();
    fs::path config = environment(L"VENDORSYNC_CONFIG");
    if (config.empty()) config = root / L"services.ini";
    wchar_t address[32]{};
    GetPrivateProfileStringW(L"services", L"host", L"", address, 32, config.c_str());
    host = address;
    auto number = GetPrivateProfileIntW(L"services", L"backend", 0, config.c_str());
    if (host != L"127.0.0.1" || !number || number > 65535) return 2;
    port = static_cast<INTERNET_PORT>(number);
    auto token = environment(L"VENDORSYNC_TOKEN");
    if (!token.empty()) headers += L"X-VendorSync: " + token + L"\r\n";
    fs::path data = environment(L"VENDORSYNC_DATA");
    fs::path dir = (data.empty() ? root / L"data" : data) / L"incoming";
    fs::create_directories(dir);
    HANDLE folder = CreateFileW(dir.c_str(), FILE_LIST_DIRECTORY,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
        OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (folder == INVALID_HANDLE_VALUE) {
        std::fprintf(stderr, "Open directory failed: %lu\n", GetLastError());
        return 1;
    }
    std::thread(deliver).detach();
    // Arm notifications concurrently with the initial scan. Duplicate deliveries
    // are idempotent by filename and digest in FastAPI.
    std::thread([dir] { Sleep(50); rescan(dir); }).detach();
    alignas(DWORD) BYTE buffer[65536];
    // A small buffer makes the real Windows overflow path reproducible in tests.
    const DWORD capacity = environment(L"VENDORSYNC_TEST_SMALL_BUFFER") == L"1" ? 256u : static_cast<DWORD>(sizeof(buffer));
    std::puts("Watching incoming documents");
    for (;;) {
        DWORD bytes = 0;
        if (!ReadDirectoryChangesW(folder, buffer, capacity, FALSE,
                                   FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE, &bytes, nullptr, nullptr)) {
            if (GetLastError() == ERROR_NOTIFY_ENUM_DIR) { std::puts("Rescan after overflow"); rescan(dir); continue; }
            std::fprintf(stderr, "Watch failed: %lu\n", GetLastError());
            CloseHandle(folder);
            ExitProcess(1);
        }
        if (!bytes) { std::puts("Rescan after overflow"); rescan(dir); continue; }
        for (DWORD offset = 0; offset < bytes;) {
            auto* info = reinterpret_cast<FILE_NOTIFY_INFORMATION*>(buffer + offset);
            if (info->Action == FILE_ACTION_ADDED || info->Action == FILE_ACTION_MODIFIED || info->Action == FILE_ACTION_RENAMED_NEW_NAME) {
                fs::path path = dir / std::wstring(info->FileName, info->FileNameLength / sizeof(wchar_t));
                enqueue(path);
            }
            if (!info->NextEntryOffset) break;
            offset += info->NextEntryOffset;
        }
    }
}
