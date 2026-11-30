"""Exercise the shipped C# HTTP client against the real Python queue on loopback."""

import json
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(ROOT / "server"), str(ROOT / "server/tests")]

from queue_worker import JobStore, MIB
from server import DownloadHandler, DownloadServer
from test_server import Browser, TEST_PASSWORD, TEST_USER, VideoSource


CONTRACT = json.loads((ROOT / "tests/fixtures/vps-contract/v1.json").read_text(encoding="utf-8"))
JOBS = "/api/remote/jobs"
LEGACY_JOB = "f" * 32


def require(condition, description):
    if not condition:
        raise AssertionError(description)


class Faults:
    def __init__(self):
        self.lock = threading.Lock()
        self.puts = []
        self.receipts = []
        self.range_requests = []
        self.drop_receipts = True
        self.legacy_capabilities = False
        self.cut = None


class ContractHandler(DownloadHandler):
    def send_json(self, status, data, **kwargs):
        faults = self.server.faults
        if self.command == "PUT" and self.path.startswith(JOBS + "/") and status == 200:
            if self.path != f"{JOBS}/{LEGACY_JOB}":
                with faults.lock:
                    faults.puts.append(self.path)
                    if len(faults.puts) == 1:
                        self.close_connection = True
                        return
        if self.path == "/api/remote/capabilities" and status == 200 and faults.legacy_capabilities:
            data = CONTRACT["legacyCapabilities"]
        super().send_json(status, data, **kwargs)

    def send_empty(self, status):
        faults = self.server.faults
        if self.command == "POST" and self.path.endswith("/received") and status == 204:
            with faults.lock:
                faults.receipts.append(self.path)
                if faults.drop_receipts:
                    self.close_connection = True
                    return
        super().send_empty(status)

    def stream_file(self, stream, info, filename):
        faults = self.server.faults
        if self.command == "GET" and self.path != f"{JOBS}/{LEGACY_JOB}/file":
            with faults.lock:
                if faults.cut is None:
                    faults.cut = (info.st_size // 2, f'"{info.st_size:x}-{info.st_mtime_ns:x}"')
                    self.command = "HEAD"
                    try:
                        super().stream_file(stream, info, filename)
                    finally:
                        self.command = "GET"
                    self.wfile.write(stream.read(faults.cut[0]))
                    self.close_connection = True
                    return
                faults.range_requests.append((self.headers.get("Range"), self.headers.get("If-Range")))
        super().stream_file(stream, info, filename)


def wait_for(browser, path, predicate):
    deadline = time.monotonic() + 15
    while True:
        response = browser.request("GET", path)
        require(response.status == 200, f"GET {path} returned {response.status}")
        data = response.json()
        if predicate(data):
            return data
        require(time.monotonic() < deadline, f"Timed out waiting for {path}")
        time.sleep(0.05)


def exercise(root, client, source, server, db_path):
    port = server.server_port
    faults = server.faults
    browser = Browser(port)
    legacy_path = f"{JOBS}/{LEGACY_JOB}"
    legacy_body = {"url": source.url("legacy.mp4"), **CONTRACT["legacyOptions"]}
    submitted_at = time.time()
    require(browser.request("PUT", legacy_path, body=legacy_body).status == 200,
            "The current server must still accept the legacy v1 request.")
    require(browser.request("PUT", legacy_path, body={**legacy_body, "quality": "720"}).status == 409,
            "A previously accepted identifier cannot be reused with a different request.")
    legacy = wait_for(browser, legacy_path, lambda job: job["state"] == "completed")

    def run_client(phase):
        subprocess.run([*client, phase, f"http://127.0.0.1:{port}/", TEST_USER, TEST_PASSWORD,
                        str(root), source.url("current.mp4")], check=True, timeout=30)

    run_client("receive")
    require(len(faults.puts) >= 2 and len(set(faults.puts)) == 1,
            "Losing the real PUT reply must replay the same idempotency key.")
    current_path = faults.puts[0]
    start, etag = faults.cut
    require(faults.range_requests == [(f"bytes={start}-{legacy['size'] - 1}", etag)],
            "The real retry must request exactly the missing bytes with the original ETag.")
    require(len(faults.receipts) >= 1 and set(faults.receipts) == {current_path + "/received"},
            "Only the published file may be acknowledged.")
    receipt_count = len(faults.receipts)
    faults.drop_receipts = False
    run_client("replay")
    require(faults.receipts[receipt_count:] == [current_path + "/received"],
            "A restarted client must replay the saved receipt exactly once.")
    run_client("replay")
    require(len(faults.receipts) == receipt_count + 1,
            "Delivering the receipt must retire the local replay record.")

    page = browser.request("GET", JOBS).json()
    require(page["unclaimedLimitBytes"] == CONTRACT["unclaimedLimitBytes"] and
            page["unclaimedBytes"] == legacy["size"], "The other file must remain charged exactly once.")
    current_id = current_path.rsplit("/", 1)[1]
    received = next(job for job in page["jobs"] if job["id"] == current_id)
    require(received["expiresAt"] - received["deleteAfter"] ==
            CONTRACT["retentionSeconds"] - CONTRACT["protectedSeconds"], "The retention windows must remain stable.")
    require(submitted_at <= received["expiresAt"] - CONTRACT["retentionSeconds"] <= time.time(),
            "The retention window must start with the completed result.")
    require(browser.request("HEAD", current_path + "/file").status == 200,
            "A receipt must leave the retained file accessible.")

    with sqlite3.connect(db_path) as db:
        db.execute("UPDATE remote_jobs SET expires_at = ? WHERE id = ?", (time.time() - 1, LEGACY_JOB))
    wait_for(browser, legacy_path, lambda job: job.get("expired") and job["state"] == "failed")
    require(browser.request("GET", legacy_path + "/file").status == 410, "The expired file must return Gone.")
    wait_for(browser, JOBS, lambda queue: queue["unclaimedBytes"] == 0)
    faults.legacy_capabilities = True
    run_client("legacy")


def main(client):
    with tempfile.TemporaryDirectory(prefix="vd-vps-contract-") as directory:
        root = Path(directory)
        fixture = root / "fixture.mp4"
        subprocess.run(["ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=80x64:r=4:d=1",
                        "-c:v", "mpeg4", "-movflags", "+faststart", str(fixture)], check=True, timeout=15)
        source = VideoSource(fixture.read_bytes())
        store = JobStore(root / "vps", max_concurrent=2, disk_reserve=64 * MIB)
        try:
            with DownloadServer(("127.0.0.1", 0), store, f"{TEST_USER}:{TEST_PASSWORD}".encode()) as server:
                server.RequestHandlerClass = ContractHandler
                server.faults = Faults()
                worker = threading.Thread(target=server.serve_forever)
                worker.start()
                try:
                    exercise(root, client, source, server, root / "vps/queue.sqlite3")
                finally:
                    server.shutdown()
                    worker.join()
        finally:
            store.close()
            source.close()
    print("PASS: live Windows/VPS v1 contract, idempotent submission, Range resume, receipt replay, quota and expiry")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("Pass the built contract client command, e.g. dotnet path/to/VideoDownloader.VpsContractTests.dll")
    main(sys.argv[1:])
