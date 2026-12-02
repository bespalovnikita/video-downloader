import base64
import http.client
import io
import json
import os
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from contextlib import contextmanager
from dataclasses import dataclass
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace
from unittest import mock
from urllib.parse import urlsplit

SERVICE = Path(__file__).resolve().parents[1] / "server.py"
TEST_USER = "test-user"
TEST_PASSWORD = "test-password-for-local-integration"
AUTHORIZATION = "Basic " + base64.b64encode(f"{TEST_USER}:{TEST_PASSWORD}".encode()).decode()
HAS_MEDIA_TOOLS = all(shutil.which(tool) for tool in ("yt-dlp", "ffmpeg", "ffprobe"))
PAGE_TOKEN = "private-page-fixture-token"
MEDIA_TOKEN = "private-media-fixture-token"
DENIAL_DETAIL = "Private fixture denial detail"


@dataclass
class Response:
    status: int
    headers: dict[str, str]
    body: bytes

    def json(self):
        return json.loads(self.body)


class Browser:
    def __init__(self, port):
        self.port = port

    def request(self, method, path, *, body=None, headers=None, authenticated=True):
        request_headers = {"X-Video-Downloader": "1"}
        if authenticated:
            request_headers["Authorization"] = AUTHORIZATION
        if body is not None:
            request_headers["Content-Type"] = "application/json"
            body = json.dumps(body).encode()
        request_headers.update(headers or {})
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=3)
        try:
            connection.request(method, path, body=body, headers=request_headers)
            response = connection.getresponse()
            return Response(
                response.status,
                {key.lower(): value for key, value in response.getheaders()},
                response.read(),
            )
        finally:
            connection.close()


class VideoSource:
    def __init__(self, data):
        self.transfer_requested = threading.Event()
        self.release_transfer = threading.Event()
        self.paused_transfers = set()
        self.transfers = threading.Condition()
        self.client_hints = {}
        source = self

        class Handler(BaseHTTPRequestHandler):
            def media_bytes(self):
                if urlsplit(self.path).path == "/broken.mp4":
                    return b"invalid media fixture"
                return data

            def do_HEAD(self):
                self.send_response(200)
                self.send_header("Content-Type", "video/mp4")
                self.send_header("Content-Length", str(len(self.media_bytes())))
                self.end_headers()

            def do_GET(self):
                path = urlsplit(self.path).path
                source.client_hints[path] = self.headers.get("Sec-CH-UA", "")
                if path in {"/forbidden-page", "/forbidden-media.mp4"}:
                    self.send_error(403, DENIAL_DETAIL)
                    return
                if path == "/playable-page":
                    html = (
                        '<html><title>Video fixture</title>'
                        f'<video src="/forbidden-media.mp4?token={MEDIA_TOKEN}"></video></html>'
                    ).encode()
                    self.send_response(200)
                    self.send_header("Content-Type", "text/html")
                    self.send_header("Content-Length", str(len(html)))
                    self.end_headers()
                    self.wfile.write(html)
                    return
                if path == "/collection":
                    html = (b'<html><title>Fixture collection</title>'
                            b'<video src="/first.mp4"></video><video src="/second.mp4"></video></html>')
                    self.send_response(200)
                    self.send_header("Content-Type", "text/html")
                    self.send_header("Content-Length", str(len(html)))
                    self.end_headers()
                    self.wfile.write(html)
                    return
                self.do_HEAD()
                if path.startswith("/slow"):
                    source.transfer_requested.set()
                    with source.transfers:
                        source.paused_transfers.add(path)
                        source.transfers.notify_all()
                    if not source.release_transfer.wait(15):
                        return
                try:
                    self.wfile.write(self.media_bytes())
                except (BrokenPipeError, ConnectionResetError):
                    pass

            def log_message(self, *_):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    def url(self, path):
        return f"http://127.0.0.1:{self.server.server_port}/{path}"

    def close(self):
        self.release_transfer.set()
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=3)


class ServerIntegrationTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(prefix="video-downloader-test-")
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.server_log = self.directory / "server.log"

    def start_service(self, **settings):
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            port = listener.getsockname()[1]
        env = dict(
            os.environ,
            VD_DATA_DIR=str(self.directory / "data"),
            VD_SERVER_HOST="127.0.0.1",
            VD_SERVER_PORT=str(port),
            VD_SERVER_USER=TEST_USER,
            VD_SERVER_PASSWORD=TEST_PASSWORD,
            NO_PROXY="127.0.0.1,localhost",
            no_proxy="127.0.0.1,localhost",
        )
        env.update(settings)
        with self.server_log.open("ab") as output:
            process = subprocess.Popen(
                [sys.executable, "-u", str(SERVICE)],
                env=env,
                stdout=output,
                stderr=subprocess.STDOUT,
            )
        self.addCleanup(self.stop_service, process)
        browser = Browser(port)
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline and process.poll() is None:
            try:
                if browser.request("GET", "/api/jobs").status == 200:
                    return process, browser
            except OSError:
                pass
            time.sleep(0.05)
        self.fail(f"Service did not start:\n{self.server_log.read_text(errors='replace')}")

    @staticmethod
    def stop_service(process):
        if process.poll() is not None:
            return
        process.terminate()
        try:
            process.wait(timeout=8)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait(timeout=3)
            raise

    def make_video_source(self):
        fixture = self.directory / "fixture.mp4"
        subprocess.run(
            [
                "ffmpeg", "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=80x64:r=4:d=1",
                "-c:v", "mpeg4", "-movflags", "+faststart", str(fixture),
            ],
            check=True,
            timeout=12,
        )
        source = VideoSource(fixture.read_bytes())
        self.addCleanup(source.close)
        return source

    def queue(self, browser):
        response = browser.request("GET", "/api/jobs")
        self.assertEqual(response.status, 200, response.body)
        return response.json()

    def start_jobs(self, browser):
        response = browser.request("POST", "/api/start")
        self.assertLess(response.status, 300, response.body)

    def wait_for_queue(self, browser, condition, timeout=20):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            queue = self.queue(browser)
            if condition(queue):
                return queue
            time.sleep(0.1)
        self.fail(f"Queue did not reach expected state: {queue!r}\n{self.server_log.read_text(errors='replace')}")

    @staticmethod
    def remote_body(url, **options):
        return dict({"url": url, "quality": "Best", "container": "Auto", "videoCodec": "Auto",
                     "embedMetadata": False, "embedChapters": False}, **options)

    def wait_for_remote(self, browser, path, state, timeout=20):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            response = browser.request("GET", path)
            self.assertEqual(response.status, 200, response.body)
            job = response.json()
            if job["state"] == state:
                return job
            if job["state"] in {"failed", "interrupted", "received", "cancelled"}:
                break
            time.sleep(0.05)
        self.fail(f"Remote job did not reach {state}: {job!r}\n{self.server_log.read_text(errors='replace')}")

    def test_browser_queue_is_shared_persistent_and_explicit(self):
        process, pc = self.start_service()
        second_browser = Browser(pc.port)
        for path in ("/", "/status", "/api/jobs", "/api/jobs/1/file"):
            with self.subTest(path=path):
                response = pc.request("GET", path, authenticated=False)
                self.assertEqual(response.status, 401)
                self.assertTrue(response.headers["www-authenticate"].startswith("Basic "))

        home = pc.request("GET", "/")
        self.assertEqual(home.status, 200)
        self.assertIn("text/html", home.headers["content-type"])
        status = pc.request("GET", "/status")
        self.assertEqual(status.status, 200)
        self.assertEqual(status.headers["cache-control"], "no-store")
        self.assertEqual(status.body, home.body)
        self.assertIn(b'id="server-storage"', status.body)
        empty = self.queue(pc)
        self.assertEqual(empty["jobs"], [])
        self.assertFalse(empty["running"])
        self.assertGreaterEqual(empty["freeDiskBytes"], 0)
        self.assertLessEqual(empty["freeDiskBytes"], shutil.disk_usage(self.directory / "data").total)

        first = "https://example.com/video.mp4?key=A"
        second = "https://example.com/video.mp4?key=a"
        invalid = pc.request("POST", "/api/jobs", body={"urls": [first, "file:///movie.mp4"]})
        self.assertEqual(invalid.status, 400, invalid.body)
        invalid = pc.request("POST", "/api/jobs", body={"urls": ["https://example.com/\ud800"]})
        self.assertEqual(invalid.status, 400, invalid.body)
        invalid_header = pc.request("POST", "/api/jobs", body={"urls": [first]}, headers={"X-Video-Downloader": "0"})
        self.assertEqual(invalid_header.status, 403, invalid_header.body)
        self.assertEqual(self.queue(pc)["jobs"], [])

        result = pc.request("POST", "/api/jobs", body={"urls": [first, first, second]})
        self.assertLess(result.status, 300, result.body)
        self.assertEqual(result.json()["added"], 2)
        original = self.queue(second_browser)
        self.assertFalse(original["running"])
        self.assertEqual([(job["url"], job["status"]) for job in original["jobs"]], [
            (first, "queued"),
            (second, "queued"),
        ])
        queued_file = f"/api/jobs/{original['jobs'][0]['id']}/file"
        self.assertEqual(pc.request("GET", queued_file).status, 404)

        self.stop_service(process)
        _, reopened = self.start_service()
        restored = self.queue(reopened)
        self.assertEqual(restored["jobs"], original["jobs"])
        self.assertEqual(restored["running"], original["running"])
        removed = reopened.request("DELETE", f"/api/jobs/{original['jobs'][0]['id']}")
        self.assertLess(removed.status, 300, removed.body)
        self.assertEqual(self.queue(reopened)["jobs"], original["jobs"][1:])

    def test_remote_auth_idempotency_and_real_free_space_gate(self):
        # Set a reserve larger than any real test volume without filling the host disk.
        process, client = self.start_service(VD_SERVER_MAX_CONCURRENT="2", VD_SERVER_FREE_RESERVE_MIB="1000000000")
        capabilities = "/api/remote/capabilities"
        self.assertEqual(client.request("GET", capabilities, authenticated=False).status, 401)
        probe = client.request("GET", capabilities).json()
        self.assertEqual(probe["version"], 1)
        self.assertEqual(probe["maxConcurrent"], 2)
        self.assertGreaterEqual(probe["freeDiskBytes"], 0)
        self.assertLessEqual(probe["freeDiskBytes"], shutil.disk_usage(self.directory / "data").total)
        path = "/api/remote/jobs/" + "a" * 32
        url = "https://example.invalid/video.mp4"
        body = self.remote_body(url, container="WEBM")
        self.assertEqual(client.request("PUT", path, body=body, authenticated=False).status, 401)
        self.assertEqual(client.request("PUT", path, body=body, headers={"X-Video-Downloader": "0"}).status, 403)
        self.assertEqual(client.request("PUT", "/api/remote/jobs/" + "A" * 32, body=body).status, 404)
        self.assertEqual(client.request("PUT", path, body=self.remote_body(url, quality=["720"])).status, 400)
        self.assertEqual(client.request("PUT", path, body=self.remote_body(url, embedChapters=1)).status, 400)
        self.assertEqual(client.request("PUT", path, body=body).json()["state"], "queued")
        self.assertEqual(client.request("PUT", path, body=dict(body, container="WebM")).json()["state"], "queued")
        self.assertEqual(client.request("PUT", path, body=dict(body, url=url + "?different=1")).status, 409)
        self.assertEqual(client.request("POST", path + "/received").status, 409)
        browser_queue = self.queue(client)
        self.assertEqual(browser_queue["jobs"], [])
        self.assertFalse(browser_queue["running"])

        second = "/api/remote/jobs/" + "b" * 32
        self.assertEqual(client.request("PUT", second, body=body).json()["state"], "queued")
        self.assertEqual(client.request("DELETE", second).status, 204)
        self.assertEqual(client.request("DELETE", second).status, 204)
        tombstone = "/api/remote/jobs/" + "c" * 32
        self.assertEqual(client.request("DELETE", tombstone).status, 204)
        self.assertEqual(client.request("PUT", tombstone, body=body).json()["state"], "cancelled")

        self.stop_service(process)
        _, reopened = self.start_service(VD_SERVER_MAX_CONCURRENT="2", VD_SERVER_FREE_RESERVE_MIB="1000000000")
        self.assertEqual(reopened.request("GET", path).json()["state"], "queued")
        self.assertEqual(reopened.request("GET", second).json()["state"], "cancelled")

    def test_remote_file_manager_lists_pages_and_protects_mutations(self):
        _, client = self.start_service(VD_SERVER_FREE_RESERVE_MIB="1000000000")
        queue = "/api/remote/jobs"
        self.assertEqual(client.request("GET", queue, authenticated=False).status, 401)
        self.assertEqual(client.request("GET", queue + "?after=invalid").status, 400)
        body = self.remote_body("https://example.invalid/video.mp4?token=private")
        ids = [f"{index:032x}" for index in range(1, 27)]
        for job_id in ids:
            self.assertEqual(client.request("PUT", f"{queue}/{job_id}", body=body).status, 200)

        page = client.request("GET", queue).json()
        self.assertEqual([job["id"] for job in page["jobs"]], ids[:25])
        self.assertEqual(page["jobs"][0]["source"], "example.invalid")
        self.assertNotIn("private", json.dumps(page))
        self.assertGreaterEqual(page["freeDiskBytes"], 0)
        last_page = client.request("GET", f"{queue}?after={page['next']}").json()
        self.assertEqual([job["id"] for job in last_page["jobs"]], ids[25:])
        self.assertIsNone(last_page["next"])
        last = f"{queue}/{ids[-1]}"
        self.assertEqual(client.request("DELETE", last + "/file").status, 409)
        self.assertEqual(client.request("DELETE", last + "/remove", authenticated=False).status, 401)
        self.assertEqual(client.request("DELETE", last + "/remove").status, 204)
        cancelled = client.request("GET", last).json()
        self.assertEqual(cancelled["state"], "cancelled")
        self.assertTrue(cancelled["removed"])
        self.assertIsNone(client.request("GET", queue).json()["next"])

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_remote_priority_notices_and_received_filter(self):
        source = self.make_video_source()
        _, client = self.start_service(VD_SERVER_MAX_CONCURRENT="1")
        queue = "/api/remote/jobs"
        first, second, priority = (f"{queue}/{index:032x}" for index in range(1, 4))
        for path, name in ((first, "slow-first.mp4"), (second, "second.mp4"), (priority, "priority.mp4")):
            self.assertEqual(client.request("PUT", path, body=self.remote_body(source.url(name))).status, 200)
        self.wait_for_remote(client, first, "downloading")
        self.assertEqual(client.request("GET", second).json()["waitingReason"], "slots")
        self.assertEqual(client.request("POST", priority + "/priority", authenticated=False).status, 401)
        self.assertEqual(client.request("POST", first + "/priority").status, 409)
        self.assertEqual(client.request("POST", priority + "/priority").status, 204)
        page = client.request("GET", queue).json()["jobs"]
        self.assertTrue(next(job for job in page if job["id"] == priority.rsplit("/", 1)[1])["prioritized"])
        self.assertEqual(client.request("GET", queue + "?received=1").json()["jobs"], [])
        source.release_transfer.set()
        self.wait_for_remote(client, first, "completed")
        first_id = first.rsplit("/", 1)[1]
        with sqlite3.connect(self.directory / "data" / "queue.sqlite3") as db:
            db.execute("UPDATE remote_jobs SET expires_at = ? WHERE id = ?", (time.time() + 1800, first_id))
        self.assertEqual(client.request("GET", "/api/remote/notices").json()["expiring"], [first_id])
        self.assertEqual(client.request("POST", first + "/received").status, 204)
        self.wait_for_remote(client, priority, "completed")
        self.assertEqual(client.request("GET", second).json()["state"], "queued")
        received, = client.request("GET", queue + "?received=1").json()["jobs"]
        self.assertEqual(received["id"], first_id)
        self.assertEqual(client.request("GET", "/api/remote/notices").json()["expiring"], [])

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_remote_file_manager_removes_only_the_selected_result(self):
        source = self.make_video_source()
        _, client = self.start_service(VD_SERVER_MAX_CONCURRENT="1")
        queue = "/api/remote/jobs"
        job_id = "a" * 32
        path = f"{queue}/{job_id}"
        body = self.remote_body(source.url("manager.mp4"))
        self.assertEqual(client.request("PUT", path, body=body).status, 200)
        self.wait_for_remote(client, path, "completed")
        result = self.directory / "data" / "files" / job_id
        job, = client.request("GET", queue).json()["jobs"]
        self.assertEqual(job["state"], "completed")
        self.assertEqual(job["size"], result.stat().st_size)
        self.assertGreater(job["expiresAt"], time.time())
        self.assertEqual(client.request("DELETE", path + "/file", headers={"X-Video-Downloader": "0"}).status, 403)
        self.assertEqual(client.request("DELETE", path).status, 204)  # Cancelling a stale active row cannot delete a file.
        self.assertTrue(result.is_file())
        self.assertEqual(client.request("DELETE", path + "/file").status, 409)
        self.assertEqual(client.request("DELETE", path + "/remove", headers={"X-Video-Downloader": "0"}).status, 403)
        for _ in range(2):
            self.assertEqual(client.request("DELETE", path + "/remove").status, 204)
        self.assertFalse(result.exists())
        self.assertEqual(client.request("GET", queue).json()["jobs"], [])
        self.assertEqual(client.request("GET", path + "/file").status, 404)
        self.assertEqual(client.request("POST", path + "/received").status, 204)
        self.assertEqual(client.request("PUT", path, body=body).json()["state"], "failed")

        received_id = "b" * 32
        received = f"{queue}/{received_id}"
        self.assertEqual(client.request("PUT", received, body=body).status, 200)
        self.wait_for_remote(client, received, "completed")
        self.assertEqual(client.request("POST", received + "/received").status, 204)
        self.assertEqual(client.request("DELETE", received + "/remove").status, 204)
        self.assertFalse((self.directory / "data" / "files" / received_id).exists())
        self.assertEqual(client.request("GET", received).json()["state"], "received")
        self.assertEqual(client.request("GET", queue).json()["jobs"], [])

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_four_delegated_transfers_and_receipt_backpressure(self):
        source = self.make_video_source()
        process, client = self.start_service()
        assignments = [f"/api/remote/jobs/{index:032x}" for index in range(1, 6)]
        urls = [source.url(f"slow-{index}.mp4") for index in range(1, 6)]
        self.assertEqual(client.request("POST", "/api/jobs", body={"urls": [urls[0]]}).json()["added"], 1)
        for assignment, url in zip(assignments, urls, strict=True):
            response = client.request("PUT", assignment, body=self.remote_body(url))
            self.assertEqual(response.status, 200, response.body)
        with source.transfers:
            self.assertTrue(source.transfers.wait_for(lambda: len(source.paused_transfers) >= 4, timeout=12),
                            f"Four real downloads did not reach their source: {source.paused_transfers}")
            self.assertEqual(len(source.paused_transfers), 4)
        self.assertEqual(client.request("GET", assignments[-1]).json()["state"], "queued")
        self.assertFalse(self.queue(client)["running"])

        source.release_transfer.set()
        for assignment in assignments[:4]:
            self.wait_for_remote(client, assignment, "completed")
        self.assertEqual(client.request("GET", assignments[-1]).json()["state"], "queued")
        first = assignments[0]
        result = client.request("GET", first).json()
        self.assertTrue(result["filename"].endswith(" [slow-1].mp4"), result)
        self.assertEqual(client.request("DELETE", first).status, 204)
        self.assertEqual(client.request("GET", first).json()["state"], "completed")
        initial = client.request("GET", first + "/file", headers={"Range": "bytes=0-15"})
        self.assertEqual(initial.status, 206, initial.body)
        remaining = client.request("GET", first + "/file", headers={"Range": "bytes=16-", "If-Range": initial.headers["etag"]})
        self.assertEqual(remaining.status, 206, remaining.body)
        content = initial.body + remaining.body
        self.assertEqual(len(content), result["size"])
        result_path = self.directory / "data" / "files" / first.rsplit("/", 1)[1]
        self.assertTrue(result_path.exists())
        self.assertEqual(client.request("POST", first + "/received", authenticated=False).status, 401)
        self.assertEqual(client.request("POST", first + "/received", headers={"X-Video-Downloader": "0"}).status, 403)
        self.assertEqual(client.request("POST", first + "/received").status, 204)
        self.assertTrue(result_path.exists())
        self.assertEqual(client.request("GET", first + "/file").body, content)
        self.assertEqual(client.request("DELETE", first + "/file").status, 409)
        self.assertEqual(client.request("POST", first + "/received").status, 204)
        self.assertEqual(client.request("PUT", first, body=self.remote_body(urls[0])).json()["state"], "received")
        self.wait_for_remote(client, assignments[-1], "completed")
        self.assertEqual(self.queue(client)["jobs"][0]["status"], "queued")

        # A receipt survives restart while the copy is retained until its original deadline.
        self.stop_service(process)
        _, reopened = self.start_service()
        self.assertEqual(reopened.request("GET", first).json()["state"], "received")
        self.assertTrue(result_path.exists())
        self.assertEqual(reopened.request("POST", first + "/received").status, 204)
        with sqlite3.connect(self.directory / "data" / "queue.sqlite3") as db:
            db.execute("UPDATE remote_jobs SET expires_at = ? WHERE id = ?", (time.time() - 1, first.rsplit("/", 1)[1]))
        deadline = time.monotonic() + 5
        while result_path.exists() and time.monotonic() < deadline:
            time.sleep(0.05)
        self.assertFalse(result_path.exists())
        self.assertEqual(reopened.request("GET", first + "/file").status, 404)
        self.assertEqual(reopened.request("POST", first + "/received").status, 204)

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_remote_result_quota_serializes_publication_and_rejects_oversized_video(self):
        with mock.patch.object(sys, "path", [str(SERVICE.parent), *sys.path]):
            from queue_worker import (
                MIB,
                REMOTE_RESULT_LIMIT,
                REMOTE_RESULT_TOO_LARGE,
                JobStore,
                RemoteOptions,
            )

        source = self.make_video_source()
        size = (self.directory / "fixture.mp4").stat().st_size
        self.assertEqual(REMOTE_RESULT_LIMIT, 15_000_000_000)
        options = RemoteOptions("Best", "Auto", "Auto", False, False)
        first, second, oversized = ("a" * 32, "b" * 32, "c" * 32)
        with mock.patch("queue_worker.REMOTE_RESULT_LIMIT", 2 * size - 1):
            store = JobStore(self.directory / "data", max_concurrent=2, disk_reserve=64 * MIB)
            try:
                store.put_remote(first, source.url("first.mp4"), options)
                store.put_remote(second, source.url("second.mp4"), options)
                deadline = time.monotonic() + 12
                while not any(store.get_remote(job).get("waitingForSpace") for job in (first, second)):
                    self.assertLess(time.monotonic(), deadline, (store.get_remote(first), store.get_remote(second)))
                    time.sleep(0.05)
                jobs = {job: store.get_remote(job) for job in (first, second)}
                ready, = (job for job, value in jobs.items() if value["state"] == "completed")
                waiting = second if ready == first else first
                self.assertEqual(store.list_remote("")["unclaimedBytes"], size)
                self.assertTrue(store.receive_remote(ready))
                while store.get_remote(waiting)["state"] != "completed":
                    self.assertLess(time.monotonic(), deadline, store.get_remote(waiting))
                    time.sleep(0.05)
                self.assertTrue(store.receive_remote(waiting))
                self.assertEqual(store.list_remote("")["unclaimedBytes"], 0)
                with mock.patch("queue_worker.REMOTE_RESULT_LIMIT", size - 1):
                    store.put_remote(oversized, source.url("oversized.mp4"), options)
                    while store.get_remote(oversized)["state"] != "failed":
                        self.assertLess(time.monotonic(), deadline, store.get_remote(oversized))
                        time.sleep(0.05)
                    self.assertEqual(store.get_remote(oversized)["error"], REMOTE_RESULT_TOO_LARGE)
            finally:
                store.close()

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_late_transfer_retries_keep_the_same_partial_and_respect_failure_boundaries(self):
        with mock.patch.object(sys, "path", [str(SERVICE.parent), *sys.path]):
            from queue_worker import MIB, JobStore, RemoteOptions

        self.make_video_source()
        media = (self.directory / "fixture.mp4").read_bytes()
        store = JobStore(self.directory / "data", yt_dlp="fixture-engine", max_concurrent=1, disk_reserve=64 * MIB)
        child = store._child
        wait_for_retry = store._wait_for_retry
        report_progress = store._report_progress
        launches = {}
        retry_delays = {}
        visible_progress = {}
        cancelled_job = "c" * 32
        cancellation_ready = threading.Event()

        def wait(job_id, delay):
            retry_delays.setdefault(job_id, []).append(delay)
            if job_id == cancelled_job:
                cancellation_ready.set()
                wait_for_retry(job_id, delay)
            else:
                wait_for_retry(job_id, 0.01)

        def report(job_id, progress):
            visible_progress.setdefault(job_id, []).append(progress)
            report_progress(job_id, progress)

        @contextmanager
        def fixture(job_id, command):
            if command[0] != "fixture-engine":
                with child(job_id, command) as process:
                    yield process
                return
            case = command[-1].rsplit("/", 1)[-1]
            stage = Path(command[command.index("--output") + 1]).parent
            partial = stage / "media.mp4.part"
            attempts = launches.setdefault(job_id, [])
            attempt = len(attempts) + 1
            attempts.append((partial.read_bytes() if partial.exists() else b"", command))
            lines = ['__VD_REMOTE_PLAN__:{"format_id":"mp4"}', '[__VD_TRANSFER__]']
            if case == "component":
                lines[0] = '__VD_REMOTE_PLAN__:{"requested_formats.:.format_id":["v","a"]}'
                lines.append('__VD_PROGRESS__:100%|v')
            elif case == "estimate":
                lines.extend(("__VD_PROGRESS__:75%|mp4|75", "__VD_PROGRESS__:58%|mp4|80",
                              "__VD_PROGRESS__:82%|subtitle|90", "__VD_PROGRESS__:20%|mp4|20"))
            elif attempt == 1:
                percent = "80.0" if case == "boundary" else "80.5"
                lines.append(f'__VD_PROGRESS__:{percent}%|mp4')
            if attempt == 1 and case != "missing":
                partial.write_bytes(media[:-16])
            succeeded = case == "recover" and attempt == 11
            if succeeded:
                with partial.open("ab") as file:
                    file.write(media[-16:])
                output = stage / "media.mp4"
                partial.rename(output)
                lines.append('__VD_FILE__:' + json.dumps({"filepath": str(output), "title": "Resumed", "id": "fixture"}))
            else:
                if case == "processing":
                    lines.append('__VD_PROCESSING__')
                if case == "denied":
                    lines.append("ERROR: HTTP Error 403: Forbidden; connection reset")
                else:
                    lines.extend(("ERROR:", "[download] Got error: HTTP Error 503: Service Unavailable. Giving up after 3 retries"))
            yield SimpleNamespace(stdout=io.StringIO("\n".join(lines) + "\n"), wait=lambda: 0 if succeeded else 1)

        options = RemoteOptions("Best", "Auto", "Auto", False, False)
        try:
            with (mock.patch.object(store, "_child", fixture),
                  mock.patch.object(store, "_wait_for_retry", wait),
                  mock.patch.object(store, "_report_progress", report)):
                for index, (case, expected_state, expected_attempts) in enumerate((
                    ("recover", "completed", 11), ("exhausted", "failed", 11), ("boundary", "failed", 1),
                    ("missing", "failed", 1), ("component", "failed", 1), ("denied", "failed", 1),
                    ("processing", "failed", 1), ("estimate", "failed", 1),
                ), 1):
                    with self.subTest(case=case):
                        job = f"{index:032x}"
                        store.put_remote(job, f"https://example.test/{case}", options)
                        deadline = time.monotonic() + 5
                        while store.get_remote(job)["state"] in ("queued", "downloading"):
                            self.assertLess(time.monotonic(), deadline, store.get_remote(job))
                            time.sleep(0.02)
                        self.assertEqual(store.get_remote(job)["state"], expected_state)
                        self.assertEqual(len(launches[job]), expected_attempts)
                        self.assertEqual(retry_delays.get(job, []), [5, 10] + [20] * 8 if expected_attempts == 11 else [])
                        if case == "estimate":
                            self.assertEqual(visible_progress[job], [75, 20])
                        for data, command in launches[job][1:]:
                            self.assertEqual(data, media[:-16])
                            self.assertIn("--continue", command)
                            self.assertEqual(command[-3], "best*[format_id=mp4]")
                        if expected_state == "completed":
                            handle, _, _ = store.open_file(job)
                            with handle:
                                self.assertEqual(handle.read(), media)
                            self.assertTrue(store.receive_remote(job))
                store.put_remote(cancelled_job, "https://example.test/cancelled", options)
                self.assertTrue(cancellation_ready.wait(5))
                store.cancel_remote(cancelled_job)
                deadline = time.monotonic() + 3
                stage = self.directory / "data" / "staging" / cancelled_job
                while stage.exists():
                    self.assertLess(time.monotonic(), deadline, "Cancellation must interrupt the retry delay.")
                    time.sleep(0.02)
                self.assertEqual(store.get_remote(cancelled_job)["state"], "cancelled")
                self.assertEqual(len(launches[cancelled_job]), 1)
        finally:
            store.close()

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_storage_guard_covers_shared_slots_without_removing_ready_files(self):
        with mock.patch.object(sys, "path", [str(SERVICE.parent), *sys.path]):
            from queue_worker import DISK_ERROR, MIB, JobStore, RemoteOptions

        source = self.make_video_source()
        disk = SimpleNamespace(free=1024 * MIB)
        with mock.patch("queue_worker.shutil.disk_usage", return_value=disk):
            store = JobStore(self.directory / "data", max_concurrent=2, disk_reserve=64 * MIB)
            try:
                options = RemoteOptions("Best", "MP4", "H264", True, True)
                ready, active, pending = ("b" * 32, "c" * 32, "d" * 32)

                def wait_for(job_id, state):
                    deadline = time.monotonic() + 12
                    while time.monotonic() < deadline:
                        job = store.get_remote(job_id)
                        if job["state"] == state:
                            return job
                        time.sleep(0.05)
                    self.fail(f"Expected {state}, got {job!r}")

                store.put_remote(ready, source.url("direct.mp4"), options)
                wait_for(ready, "completed")
                store.add([source.url("slow-browser.mp4")])
                self.assertTrue(store.start())
                store.put_remote(active, source.url("slow-remote.mp4"), options)
                store.put_remote(pending, source.url("slow-pending.mp4"), options)
                with source.transfers:
                    self.assertTrue(source.transfers.wait_for(lambda: len(source.paused_transfers) >= 2, timeout=12))
                    self.assertEqual(source.paused_transfers, {"/slow-browser.mp4", "/slow-remote.mp4"})
                self.assertEqual(store.get_remote(pending)["state"], "queued")

                disk.free = 32 * MIB
                self.assertEqual(wait_for(active, "failed")["error"], DISK_ERROR)
                self.assertEqual(store.list_jobs()["freeDiskBytes"], 32 * MIB)
                self.assertEqual(store.remote_capabilities()["freeDiskBytes"], 32 * MIB)
                self.assertEqual(store.get_remote(pending)["state"], "queued")
                with store.open_file(ready)[0] as stream:
                    self.assertTrue(stream.read(1))
                source.release_transfer.set()
                disk.free = 1024 * MIB
                wait_for(pending, "completed")
                self.assertEqual(store.list_jobs()["jobs"][0]["error"], DISK_ERROR)
            finally:
                store.close()

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_unclaimed_remote_result_expires_and_frees_its_slot(self):
        source = self.make_video_source()
        process, client = self.start_service(VD_SERVER_MAX_CONCURRENT="1")
        root = self.directory / "data"
        database = root / "queue.sqlite3"
        first, retry = (f"/api/remote/jobs/{index:032x}" for index in (1, 2))
        first_id = first.rsplit("/", 1)[1]
        result_path = root / "files" / first_id
        body = self.remote_body(source.url("remote-expiry.mp4"))

        client.request("POST", "/api/jobs", body={"urls": [source.url("browser-expiry.mp4")]})
        self.start_jobs(client)
        browser_job, = self.wait_for_queue(client, lambda queue: queue["jobs"][0]["status"] == "completed")["jobs"]
        browser_file = root / "files" / str(browser_job["id"])

        self.assertEqual(client.request("PUT", first, body=body).status, 200)
        self.wait_for_remote(client, first, "completed")
        with sqlite3.connect(database) as db:
            expires_at, = db.execute("SELECT expires_at FROM remote_jobs WHERE id = ?", (first_id,)).fetchone()
        self.assertAlmostEqual(expires_at - time.time(), 24 * 3600, delta=5)

        # An upgrade uses the local publication time for results from older databases.
        self.stop_service(process)
        with sqlite3.connect(database) as db:
            db.execute("DROP INDEX remote_jobs_expiry")
            db.execute("ALTER TABLE remote_jobs DROP COLUMN expires_at")
        old_media_time = time.time() - 7200
        os.utime(result_path, (old_media_time, old_media_time))
        _, client = self.start_service(VD_SERVER_MAX_CONCURRENT="1")
        self.assertEqual(client.request("GET", first + "/file").status, 200)
        self.assertEqual(client.request("PUT", retry, body=body).json()["state"], "queued")
        with sqlite3.connect(database) as db:
            db.execute("UPDATE remote_jobs SET expires_at = ? WHERE id = ?", (time.time() - 1, first_id))

        # Expiry frees the slot without a request for the original assignment.
        self.wait_for_remote(client, retry, "completed")
        self.assertFalse(result_path.exists())
        expired = client.request("GET", first).json()
        self.assertEqual(expired["state"], "failed")
        self.assertTrue(expired["expired"])
        self.assertEqual(client.request("GET", first + "/file", headers={"Range": "bytes=16-"}).status, 410)
        self.assertEqual(client.request("PUT", first, body=body).json(), expired)
        self.assertEqual(client.request("POST", first + "/received").status, 204)
        self.assertEqual(client.request("GET", first).json(), expired)
        self.assertTrue(browser_file.is_file())
        self.assertEqual(client.request("GET", f"/api/jobs/{browser_job['id']}/file").status, 200)

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_remote_collection_fails_without_publishing_its_first_video(self):
        source = self.make_video_source()
        _, client = self.start_service()
        path = "/api/remote/jobs/" + "d" * 32
        response = client.request("PUT", path, body=self.remote_body(source.url("collection")))
        self.assertEqual(response.status, 200, response.body)
        job = self.wait_for_remote(client, path, "failed")
        self.assertIs(job.get("unsupported"), True, job)
        self.assertEqual(client.request("GET", path + "/file").status, 404)

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_cancelling_remote_child_keeps_other_workers_alive(self):
        source = self.make_video_source()
        _, client = self.start_service()
        first, second = [f"/api/remote/jobs/{index:032x}" for index in (6, 7)]
        for path, name in ((first, "slow-6.mp4"), (second, "slow-7.mp4")):
            self.assertEqual(client.request("PUT", path, body=self.remote_body(source.url(name))).status, 200)
        with source.transfers:
            self.assertTrue(source.transfers.wait_for(lambda: len(source.paused_transfers) == 2, timeout=12))
        self.assertEqual(client.request("DELETE", first + "/remove").status, 204)
        self.assertEqual(client.request("GET", first).json()["state"], "cancelled")
        self.assertEqual(client.request("GET", second).json()["state"], "downloading")
        source.release_transfer.set()
        self.wait_for_remote(client, second, "completed")
        self.assertEqual(client.request("GET", first + "/file").status, 404)
        stage = self.directory / "data" / "staging" / first.rsplit("/", 1)[1]
        deadline = time.monotonic() + 5
        while stage.exists() and time.monotonic() < deadline:
            time.sleep(0.05)
        self.assertFalse(stage.exists())

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_background_download_is_retrievable_and_supports_resume(self):
        source = self.make_video_source()
        process, pc = self.start_service()
        urls = [source.url("video.mp4"), source.url("broken.mp4")]
        added = pc.request("POST", "/api/jobs", body={"urls": urls})
        self.assertLess(added.status, 300, added.body)
        self.start_jobs(pc)

        # Every request ends its connection. The service finishes with the original client gone.
        reopened = Browser(pc.port)
        completed = self.wait_for_queue(reopened, lambda queue: not queue["running"])
        job, broken = completed["jobs"]
        self.assertEqual(job["status"], "completed", job)
        self.assertEqual(broken["status"], "failed", broken)
        self.assertEqual(reopened.request("GET", f"/api/jobs/{broken['id']}/file").status, 404)
        path = f"/api/jobs/{job['id']}/file"
        self.assertEqual(reopened.request("GET", path, authenticated=False).status, 401)

        full = reopened.request("GET", path)
        self.assertEqual(full.status, 200)
        self.assertTrue(full.headers["content-disposition"].startswith("attachment;"))
        self.assertEqual(full.headers["accept-ranges"], "bytes")
        self.assertEqual(len(full.body), job["size"])
        subprocess.run(["ffprobe", "-v", "error", "-i", "pipe:0"], input=full.body, check=True, timeout=8)
        head = reopened.request("HEAD", path)
        self.assertEqual(head.status, 200)
        self.assertEqual(head.body, b"")
        self.assertEqual(int(head.headers["content-length"]), len(full.body))

        resume = reopened.request("GET", path, headers={"Range": "bytes=16-47"})
        self.assertEqual(resume.status, 206)
        self.assertEqual(resume.headers["content-range"], f"bytes 16-47/{len(full.body)}")
        self.assertEqual(resume.body, full.body[16:48])
        suffix = reopened.request("GET", path, headers={"Range": "bytes=-23"})
        self.assertEqual(suffix.status, 206)
        self.assertEqual(suffix.body, full.body[-23:])
        beyond = reopened.request("GET", path, headers={"Range": f"bytes={len(full.body)}-"})
        self.assertEqual(beyond.status, 416)
        self.assertEqual(beyond.headers["content-range"], f"bytes */{len(full.body)}")

        self.stop_service(process)
        _, after_restart = self.start_service()
        restored = self.queue(after_restart)
        self.assertEqual(restored["jobs"], completed["jobs"])
        self.assertEqual(restored["running"], completed["running"])
        self.assertEqual(after_restart.request("GET", path).body, full.body)

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_http_403_is_reported_at_the_failed_phase_without_source_details(self):
        source = VideoSource(b"")
        self.addCleanup(source.close)
        _, pc = self.start_service()
        urls = [source.url(f"{path}?token={PAGE_TOKEN}") for path in ("forbidden-page", "playable-page")]
        added = pc.request("POST", "/api/jobs", body={"urls": urls})
        self.assertLess(added.status, 300, added.body)
        self.start_jobs(pc)

        failed = self.wait_for_queue(pc, lambda queue: not queue["running"])["jobs"]
        self.assertEqual([job["url"] for job in failed], urls)
        self.assertEqual([job["status"] for job in failed], ["failed", "failed"])
        errors = [job["error"] for job in failed]
        self.assertEqual(errors, [
            "Источник отклонил запрос данных о видео (HTTP 403).",
            "Источник отклонил запрос медиафайла (HTTP 403).",
        ])
        diagnostics = "\n".join([*errors, self.server_log.read_text(errors="replace")])
        for private_value in [PAGE_TOKEN, MEDIA_TOKEN, DENIAL_DETAIL, *urls]:
            self.assertNotIn(private_value, diagnostics)
        for path in ("/forbidden-page", "/playable-page", "/forbidden-media.mp4"):
            with self.subTest(path=path):
                self.assertIn("Chromium", source.client_hints.get(path, ""))

    @unittest.skipUnless(HAS_MEDIA_TOOLS, "requires yt-dlp, ffmpeg and ffprobe on PATH")
    def test_interrupted_download_requires_retry_and_another_start(self):
        source = self.make_video_source()
        process, pc = self.start_service()
        added = pc.request("POST", "/api/jobs", body={"urls": [source.url("slow.mp4")]})
        self.assertLess(added.status, 300, added.body)
        self.start_jobs(pc)
        self.assertTrue(source.transfer_requested.wait(12), "The real downloader did not reach the video source")
        active = self.queue(pc)["jobs"][0]
        self.assertEqual(active["status"], "downloading")
        self.assertEqual(pc.request("GET", f"/api/jobs/{active['id']}/file").status, 404)

        self.stop_service(process)
        source.release_transfer.set()
        _, reopened = self.start_service()
        restored = self.queue(reopened)
        self.assertFalse(restored["running"])
        self.assertEqual(restored["jobs"][0]["status"], "interrupted")

        retry = reopened.request("POST", f"/api/jobs/{active['id']}/retry")
        self.assertLess(retry.status, 300, retry.body)
        queued = self.queue(reopened)
        self.assertFalse(queued["running"])
        self.assertEqual(queued["jobs"][0]["status"], "queued")
        self.start_jobs(reopened)
        finished = self.wait_for_queue(reopened, lambda queue: not queue["running"])
        self.assertEqual(finished["jobs"][0]["status"], "completed", finished)


if __name__ == "__main__":
    unittest.main()
