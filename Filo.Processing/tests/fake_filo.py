"""
A local stand-in for the Filo API's worker endpoints and for S3.

It mirrors the contract of ProcessingJobsController (routes, JSON field
names, the ownership checks on WorkerId/Status) closely enough to run the
real worker against it. It is test-only: no AWS, no database.

Fault injection:
    fake.fail_routes["finalize-output"] = 500   # that route returns 500
    fake.slow_downloads[key] = 5.0              # S3 GET waits 5 s first
"""

import json
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import unquote

WORKER_KEY = "test-worker-key"

CONVERSION_TYPES = {
    "mp3": "audio/mpeg",
    "flac": "audio/flac",
    "wav": "audio/wav",
    "mp4": "video/mp4",
    "webm": "video/webm",
    "mkv": "video/x-matroska",
}


class FakeFilo:
    def __init__(self):
        self.lock = threading.Lock()
        self.jobs = {}
        self.media = {}
        self.s3 = {}
        self.s3_put_types = {}
        self.calls = []
        self.fail_routes = {}
        self.slow_downloads = {}
        self.heartbeat_status = None
        self._next_job = 1
        self._next_media = 1

        handler = _make_handler(self)
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), handler)
        self.server.daemon_threads = True
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        self._thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def start(self):
        self._thread.start()
        return self

    def stop(self):
        self.server.shutdown()
        self.server.server_close()

    # ---- seeding ----

    def add_media(self, data, file_name, content_type, owner=1, key=None):
        with self.lock:
            media_id = self._next_media
            self._next_media += 1
            # Outputs keep the processed/ key they were uploaded to, as in
            # the real API.
            key = key or f"users/{owner}/media/{media_id}-{file_name}"
            self.s3[key] = data
            self.media[media_id] = {
                "owner": owner,
                "fileName": file_name,
                "contentType": content_type,
                "key": key,
                "size": len(data),
            }
            return media_id

    def add_job(self, job_type, parameters, media_id=None, owner=1):
        with self.lock:
            job_id = self._next_job
            self._next_job += 1
            self.jobs[job_id] = {
                "id": job_id,
                "owner": owner,
                "jobType": job_type,
                "parameters": parameters,
                "mediaId": media_id,
                "status": "Queued",
                "workerId": None,
                "error": None,
                "outputMediaId": None,
                "claims": [],
            }
            return job_id

    def job(self, job_id):
        with self.lock:
            return dict(self.jobs[job_id])


def _make_handler(fake):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, *args):
            pass

        # ---- plumbing ----

        def _body(self):
            length = int(self.headers.get("Content-Length") or 0)
            return self.rfile.read(length) if length else b""

        def _send(self, status, payload=None, raw=None, content_type="application/json"):
            if raw is None and payload is not None:
                raw = json.dumps(payload).encode()
            raw = raw or b""
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            if raw:
                self.wfile.write(raw)

        # ---- S3 ----

        def do_GET(self):
            if not self.path.startswith("/s3/"):
                return self._send(404)
            key = unquote(self.path[len("/s3/"):])
            delay = fake.slow_downloads.get(key)
            if delay:
                time.sleep(delay)
            with fake.lock:
                data = fake.s3.get(key)
            if data is None:
                return self._send(403, raw=b"<Error>AccessDenied</Error>", content_type="application/xml")
            self._send(200, raw=data, content_type="application/octet-stream")

        def do_PUT(self):
            if not self.path.startswith("/s3/"):
                return self._send(404)
            key = unquote(self.path[len("/s3/"):])
            if fake.fail_routes.get("s3-put"):
                self._body()
                return self._send(fake.fail_routes["s3-put"], raw=b"<Error/>", content_type="application/xml")
            data = self._body()
            with fake.lock:
                fake.s3[key] = data
                fake.s3_put_types[key] = self.headers.get("Content-Type")
            self._send(200)

        # ---- API ----

        def do_POST(self):
            body = json.loads(self._body() or b"{}")
            parts = self.path.strip("/").split("/")

            if parts[:2] != ["api", "processing-jobs"]:
                return self._send(404)

            route = parts[-1] if len(parts) > 3 else parts[2]
            fake.calls.append((route, self.path, body))

            if self.headers.get("X-Worker-Key") != WORKER_KEY:
                return self._send(401)

            if route in fake.fail_routes:
                return self._send(fake.fail_routes[route], raw=b"injected failure", content_type="text/plain")

            worker_id = body.get("workerId")

            if route == "claim":
                return self._claim(worker_id)

            job_id = int(parts[2])

            with fake.lock:
                job = fake.jobs.get(job_id)
                owned = (
                    job is not None
                    and job["workerId"] == worker_id
                    and job["status"] == "Processing"
                )

            if route == "heartbeat":
                if fake.heartbeat_status:
                    return self._send(fake.heartbeat_status)
                return self._send(204 if owned else 409)

            if not owned:
                return self._send(409, raw=b"Job is not active for this worker.", content_type="text/plain")

            handler = getattr(self, "_" + route.replace("-", "_"), None)
            if handler is None:
                return self._send(404)
            return handler(job, body)

        def _claim(self, worker_id):
            if not worker_id:
                return self._send(400)
            with fake.lock:
                queued = [j for j in fake.jobs.values() if j["status"] == "Queued"]
                if not queued:
                    return self._send(204)
                job = min(queued, key=lambda j: j["id"])
                job["status"] = "Processing"
                job["workerId"] = worker_id
                job["claims"].append(worker_id)
                payload = {
                    "processingJobId": job["id"],
                    "mediaFileId": job["mediaId"],
                    "jobType": job["jobType"],
                    "parametersJson": json.dumps(job["parameters"]),
                }
            self._send(200, payload)

        def _finish(self, job, status, error=None, output=None):
            with fake.lock:
                job["status"] = status
                job["error"] = error
                if output is not None:
                    job["outputMediaId"] = output

        def _complete(self, job, body):
            self._finish(job, "Completed")
            self._send(204)

        def _fail(self, job, body):
            self._finish(job, "Failed", error=body.get("errorMessage"))
            self._send(204)

        def _download(self, media_id):
            media = fake.media[media_id]
            return {
                "mediaFileId": media_id,
                "downloadUrl": f"{fake.url}/s3/{media['key']}",
                "originalFileName": media["fileName"],
                "contentType": media["contentType"],
                "fileSizeBytes": media["size"],
            }

        def _source(self, job, body):
            if job["mediaId"] not in fake.media:
                return self._send(404, raw=b"Source media not found.", content_type="text/plain")
            self._send(200, self._download(job["mediaId"]))

        def _output_key(self, job, name):
            return f"processed/{job['owner']}/{job['id']}/{name}"

        def _output_upload(self, job, body):
            fmt = job["parameters"]["TargetFormat"].lower()
            self._send(200, {
                "uploadUrl": f"{fake.url}/s3/{self._output_key(job, 'output.' + fmt)}",
                "outputFileName": f"output.{fmt}",
                "contentType": CONVERSION_TYPES[fmt],
            })

        def _register(self, job, key, content_type):
            with fake.lock:
                data = fake.s3.get(key)
            if not data:
                return None
            media_id = fake.add_media(data, key.rsplit("/", 1)[-1], content_type,
                                      owner=job["owner"], key=key)
            self._finish(job, "Completed", output=media_id)
            return media_id

        def _finalize_output(self, job, body):
            fmt = job["parameters"]["TargetFormat"].lower()
            key = self._output_key(job, "output." + fmt)
            media_id = self._register(job, key, CONVERSION_TYPES[fmt])
            if media_id is None:
                return self._send(409, raw=b"Converted output has not been uploaded.", content_type="text/plain")
            self._send(200, {"processingJobId": job["id"], "outputMediaFileId": media_id, "status": "Completed"})

        def _grafting_sources(self, job, body):
            ids = job["parameters"]["MediaFileIds"]
            if any(i not in fake.media for i in ids):
                return self._send(409, raw=b"One or more source files are missing.", content_type="text/plain")
            self._send(200, [self._download(i) for i in ids])

        def _graft_ext(self, job):
            return ("mp3", "audio/mpeg") if job["parameters"]["MediaType"] == "audio" else ("mp4", "video/mp4")

        def _grafting_output_upload(self, job, body):
            ext, content_type = self._graft_ext(job)
            self._send(200, {
                "uploadUrl": f"{fake.url}/s3/{self._output_key(job, 'grafted.' + ext)}",
                "contentType": content_type,
                "outputFileName": f"grafted.{ext}",
            })

        def _grafting_finalize(self, job, body):
            ext, content_type = self._graft_ext(job)
            media_id = self._register(job, self._output_key(job, "grafted." + ext), content_type)
            if media_id is None:
                return self._send(409, raw=b"Grafted output has not been uploaded.", content_type="text/plain")
            self._send(200, {"processingJobId": job["id"], "outputMediaFileId": media_id, "status": "Completed"})

        def _loudness_result(self, job, body):
            values = [body.get(k) for k in (
                "integratedLufs", "truePeakDbfs", "loudnessRangeLu",
                "loudnessThresholdLufs", "normalizationGainDb")]
            if any(not isinstance(v, (int, float)) for v in values):
                return self._send(400, raw=b"Invalid loudness measurements.", content_type="text/plain")
            # Same safety rule as the real API.
            if body["normalizationGainDb"] + body["truePeakDbfs"] > -1.5 + 0.000001:
                return self._send(400, raw=b"Invalid or unsafe loudness values.", content_type="text/plain")
            with fake.lock:
                fake.media[job["mediaId"]]["loudness"] = body
            self._finish(job, "Completed")
            self._send(200, {"processingJobId": job["id"], "mediaFileId": job["mediaId"],
                             "normalizationGainDb": body["normalizationGainDb"]})

    return Handler
