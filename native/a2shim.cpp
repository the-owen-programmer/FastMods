// SPDX-License-Identifier: GPL-2.0-or-later
// a2shim: tiny C ABI over libaria2 for P/Invoke.
// libaria2 is not thread-safe, so one worker thread owns the session and runs the event loop;
// callers on any thread talk to it through a mutex-guarded queue + snapshot table.
#include <aria2/aria2.h>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <cstring>
#include <deque>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#ifdef _WIN32
#define A2API extern "C" __declspec(dllexport)
#else
#define A2API extern "C"
#endif

namespace {
struct Req {
    int id;
    std::string url, dir, out;
    int connections;
    int64_t speedLimit;      // bytes/s, 0 = unlimited
    bool checkCert;
};
struct Snap {
    int state = 0;           // 0 queued, 1 active, 2 complete, 3 error, 4 removed
    int64_t total = 0, done = 0, speed = 0;
    int error = 0;
    uint64_t gid = 0;
    bool finalized = false;  // terminal state seen and stats refreshed one last time
};

std::mutex mu;
std::condition_variable cv;
std::deque<Req> queue;
std::deque<uint64_t> cancels;   // gids to remove (already handed to aria2)
bool initDone = false, initOk = false;
std::map<int, Snap> snaps;
std::atomic<bool> running{false}, stopFlag{false};
std::thread worker;
int nextId = 1;

int onEvent(aria2::Session*, aria2::DownloadEvent ev, aria2::A2Gid gid, void*) {
    std::lock_guard<std::mutex> l(mu);
    for (auto& kv : snaps) {
        if (kv.second.gid != gid) continue;
        if (kv.second.finalized) continue;
        if (ev == aria2::EVENT_ON_DOWNLOAD_COMPLETE) kv.second.state = 2;
        else if (ev == aria2::EVENT_ON_DOWNLOAD_ERROR) kv.second.state = 3;
        else if (ev == aria2::EVENT_ON_DOWNLOAD_START) kv.second.state = 1;
    }
    return 0;
}

void loop(std::string logPath) {
    aria2::libraryInit();
    aria2::SessionConfig cfg;
    cfg.keepRunning = true;
    cfg.useSignalHandler = false;
    cfg.downloadEventCallback = onEvent;
    aria2::KeyVals gopts;
    gopts.push_back({"console-log-level", "warn"});
    gopts.push_back({"enable-rpc", "false"});
    gopts.push_back({"disk-cache", "64M"});
    gopts.push_back({"file-allocation", "none"});
    gopts.push_back({"max-concurrent-downloads", "16"});
    gopts.push_back({"summary-interval", "0"});
    if (!logPath.empty()) { gopts.push_back({"log", logPath}); gopts.push_back({"log-level", "warn"}); }
    aria2::Session* s = aria2::sessionNew(gopts, cfg);
    {
        std::lock_guard<std::mutex> l(mu);
        initOk = (s != nullptr); initDone = true;
        if (!s) running = false;
        cv.notify_all();
    }
    if (!s) { aria2::libraryDeinit(); return; }

    while (!stopFlag) {
        // drain commands
        {
            std::lock_guard<std::mutex> l(mu);
            while (!queue.empty()) {
                Req r = queue.front(); queue.pop_front();
                aria2::KeyVals o;
                o.push_back({"dir", r.dir});
                o.push_back({"out", r.out});
                o.push_back({"split", std::to_string(r.connections)});
                o.push_back({"max-connection-per-server", std::to_string(r.connections)});
                o.push_back({"min-split-size", "1M"});
                o.push_back({"allow-overwrite", "true"});
                o.push_back({"auto-file-renaming", "false"});
                o.push_back({"always-resume", "true"});
                o.push_back({"check-certificate", r.checkCert ? "true" : "false"});
                if (r.speedLimit > 0) o.push_back({"max-download-limit", std::to_string(r.speedLimit)});
                aria2::A2Gid gid = 0;
                std::vector<std::string> uris{r.url};
                int rc = aria2::addUri(s, &gid, uris, o);
                auto it = snaps.find(r.id);
                if (it == snaps.end()) { if (rc == 0) aria2::removeDownload(s, gid, true); continue; }  // forgotten while queued
                Snap& sn = it->second;
                if (rc != 0) { sn.state = 3; sn.error = -1; sn.finalized = true; } else { sn.gid = gid; sn.state = 0; }
            }
            while (!cancels.empty()) {
                uint64_t g = cancels.front(); cancels.pop_front();
                aria2::removeDownload(s, g, true);
                for (auto& kv : snaps)
                    if (kv.second.gid == g && kv.second.state < 2) { kv.second.state = 4; }
            }
        }
        int rc = aria2::run(s, aria2::RUN_ONCE);
        // snapshot progress
        {
            std::lock_guard<std::mutex> l(mu);
            for (auto& kv : snaps) {
                Snap& sn = kv.second;
                if (!sn.gid || sn.finalized) continue;
                aria2::DownloadHandle* h = aria2::getDownloadHandle(s, sn.gid);
                if (!h) continue;
                sn.total = h->getTotalLength();
                sn.done = h->getCompletedLength();
                sn.speed = h->getDownloadSpeed();
                sn.error = h->getErrorCode();
                auto st = h->getStatus();
                if (st == aria2::DOWNLOAD_ACTIVE) sn.state = 1;
                else if (st == aria2::DOWNLOAD_COMPLETE) sn.state = 2;
                else if (st == aria2::DOWNLOAD_ERROR) sn.state = 3;
                else if (st == aria2::DOWNLOAD_REMOVED) sn.state = 4;
                if (sn.state >= 2) sn.finalized = true;
                aria2::deleteDownloadHandle(h);
            }
        }
        if (rc != 1) {  // nothing active: wait for a command instead of spinning
            std::unique_lock<std::mutex> l(mu);
            cv.wait_for(l, std::chrono::milliseconds(50), [] { return !queue.empty() || stopFlag; });
        }
    }
    aria2::sessionFinal(s);
    aria2::libraryDeinit();
    running = false;
}
} // namespace

// Start the worker and wait until the aria2 session exists. Returns 1 on success, 0 if the session could not be created.
A2API int a2_start(const char* logPath) {
    std::unique_lock<std::mutex> l(mu);
    if (running) return initOk ? 1 : 0;
    if (worker.joinable()) { l.unlock(); worker.join(); l.lock(); }   // a previous worker that exited on its own
    running = true; stopFlag = false; initDone = false; initOk = false;
    worker = std::thread(loop, std::string(logPath ? logPath : ""));
    cv.wait(l, [] { return initDone; });
    return initOk ? 1 : 0;
}
A2API void a2_stop() {
    stopFlag = true; cv.notify_all();
    if (worker.joinable()) worker.join();
}
// Queue a download; returns a handle id (>0) to poll, or -1 if the worker is not running.
A2API int a2_add(const char* url, const char* dir, const char* outName, int connections, int64_t speedLimit, int checkCert) {
    std::lock_guard<std::mutex> l(mu);
    if (!running || !initOk) return -1;
    if (!url || !dir || !outName) return -1;
    int id = nextId++;
    snaps[id] = Snap();
    // aria2 rejects max-connection-per-server outside 1..16 (the whole addUri fails), so clamp here
    int conns = connections < 1 ? 1 : connections > 16 ? 16 : connections;
    queue.push_back({id, url, dir, outName, conns, speedLimit, checkCert != 0});
    cv.notify_all();
    return id;
}
// state: 0 queued, 1 active, 2 complete, 3 error, 4 removed, -1 unknown id
A2API int a2_poll(int id, int64_t* done, int64_t* total, int64_t* speed, int* errorCode) {
    std::lock_guard<std::mutex> l(mu);
    auto it = snaps.find(id);
    if (it == snaps.end()) return -1;
    *done = it->second.done; *total = it->second.total; *speed = it->second.speed; *errorCode = it->second.error;
    return it->second.state;
}
// Remove an unfinished download. Safe to call right before a2_forget: the gid is handed to the worker, not looked up later.
static void cancelLocked(int id) {
    for (auto q = queue.begin(); q != queue.end(); ++q)
        if (q->id == id) { queue.erase(q); auto it = snaps.find(id); if (it != snaps.end()) { it->second.state = 4; it->second.finalized = true; } return; }
    auto it = snaps.find(id);
    if (it != snaps.end() && it->second.gid && it->second.state < 2) { cancels.push_back(it->second.gid); cv.notify_all(); }
}
A2API void a2_cancel(int id) { std::lock_guard<std::mutex> l(mu); cancelLocked(id); }
A2API void a2_forget(int id) {
    std::lock_guard<std::mutex> l(mu);
    cancelLocked(id);          // a forgotten, unfinished download must not keep running in the background
    snaps.erase(id);
}
