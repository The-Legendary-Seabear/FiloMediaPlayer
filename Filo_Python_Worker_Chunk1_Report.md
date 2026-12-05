# Filo Python Processing Worker: Chunk 1 Audit and Local Fixes

**Date:** 2026-12-04
**Scope:** Inspect, fix and test the existing worker locally. Nothing was deployed and no AWS resource was touched. No production data, credentials or jobs were used; production jobs 22 and 23 were not touched.
**Branch:** `main`. All changes are uncommitted.

---

## 1. Executive summary

**The worker's processing code works.** Conversion (all 7 supported format/codec combinations), audio and video grafting, and loudness analysis all produced correct, playable output in local tests with real FFmpeg. The worker registered each output under the right user through the real API. Production jobs 22 and 23 are stuck simply because no worker is deployed, which agrees with your conclusion. Nothing found here contradicts it.

The investigation found **seven confirmed defects**. Two would have blocked or endangered a production deployment:

1. **The worker crashes on start-up with Amazon Linux 2023's default `python3` (3.9).** `converter.py` uses `float | None` annotations, which raise `TypeError` at import time on Python below 3.10. This was reproduced on 3.9.25. **Fixed** with one line, and the full suite now passes on 3.9 and 3.11.
2. **Abandoned jobs were never recovered.** If a worker died mid-job (crash, out-of-memory, reboot, deploy, `systemctl stop`), the job stayed `Processing` forever and nobody retried it. `AttemptCount` existed but was never used. **Fixed in the API's claim**, with no schema change: jobs that go silent are reclaimed, and after 3 attempts they are failed.

The other five, all fixed:
- Every worker defaulted to the same ID, `python-worker-1`.
- There was no graceful SIGTERM handling, which systemd and Docker rely on.
- Temporary files defaulted to `/tmp`, which is RAM-backed on AL2023.
- A worker kept going after losing a job to another worker.
- `FileSizeBytes` was never recorded for uploads, which silently disabled the worker's download-size check.

**Two-worker design:** the claim is atomic (`SELECT … FOR UPDATE SKIP LOCKED` in a transaction). I verified this against a real PostgreSQL 18:
- 8 concurrent claimers took 40 jobs with **zero duplicates**;
- with the lock removed, the same test produced **192 claims for 40 jobs**, so the test genuinely detects races.

A full local end-to-end run used the **real API, real PostgreSQL, two real worker processes and real FFmpeg**, with a local S3 emulator. It completed every job type, split the work between both workers, and recovered a job from a hard-killed worker on the other worker (`AttemptCount` 2).

**Readiness:** the worker is ready for a Chunk 2 deployment, subject to the prerequisites in §7. The biggest open decisions are the **instance size and disk** for the worker, and whether it runs **on the Elastic Beanstalk instance or separately** (§8–9).

---

## 2. Current architecture

### 2.1 Files (`Filo.Processing/`)

| File | Role |
|---|---|
| `Filo.Processing.py` | Entry point: `--run` (poll forever), `--once` (one job), and the new `--check` (validate config). |
| `worker.py` | `ProcessingWorker`: claim → heartbeat thread → process → report. One job at a time per process. |
| `api_client.py` | `FiloApiClient`: `requests` session sending the `X-Worker-Key` header; one method per worker endpoint. |
| `config.py` | Settings from environment variables, plus the new validation. |
| `downloader.py` / `uploader.py` | Streamed GET and PUT against **pre-signed S3 URLs**. |
| `converter.py` | Conversion via FFmpeg (`-progress` parsing, a 1 h timeout, kills FFmpeg on error or timeout). |
| `grafter.py` | Concatenation via the FFmpeg `concat` filter (ffprobe checks the inputs and the output). |
| `normalizer.py` | `loudnorm` analysis (I = −16 LUFS, TP = −1.5 dBTP) and the gain calculation. |
| `Dockerfile` | `python:3.12-slim` + Debian `ffmpeg`, runs as non-root, `CMD … --run`. |
| `requirements.txt` | `requests>=2.32,<3`, the only third-party package. |
| `test_*.py`, `processor_test.py` | **Manual scripts, not automated tests.** They call a live API with a real job ID, and `test_converter.py` overwrites tracked files in `conversion_tests/`. I did not run them; see §8. |
| `tests/` (new) | Automated test suite (§6). |

### 2.2 How the worker talks to the system

- **Authentication:** a shared secret in the `X-Worker-Key` header, which must equal the API's `ProcessingWorker:ApiKey`. The API checks it in constant time. Worker endpoints are `[AllowAnonymous]` and check the key themselves.
- **S3 access:** the worker has **no AWS credentials** and needs none. The API issues pre-signed GET URLs (15 minutes for one source, 30 minutes for graft sources) and pre-signed PUT URLs (15/30 minutes) for outputs under `processed/{userId}/{jobId}/`.
- **Ownership checks:** every per-job endpoint requires `WorkerId == job.WorkerId` and `Status == Processing`.
- **Development vs. production configuration:** the only built-in difference is that `https://localhost:*` uses the ASP.NET development certificate (`FILO_DEV_CERT_PATH`). The default `FILO_API_URL` is the local development API.

### 2.3 Job lifecycle (as implemented)

```
API (user)  POST conversion | grafting | loudness-analysis  → job Queued
Worker      POST claim            → Processing, WorkerId, StartedAt, AttemptCount++ (new)
            heartbeat thread      → POST {id}/heartbeat every 10 s
            Conversion:  POST {id}/source → GET S3 → ffmpeg → ffprobe check
                         → POST {id}/output-upload → PUT S3 → POST {id}/finalize-output
            Grafting:    POST {id}/grafting-sources → GET S3 ×N → ffprobe+ffmpeg concat
                         → POST {id}/grafting-output-upload → PUT S3 → POST {id}/grafting-finalize
            Loudness:    POST {id}/source → GET S3 → ffmpeg loudnorm
                         → POST {id}/loudness-result (validates TP + gain ≤ −1.5)
            any error    → POST {id}/fail {errorMessage (≤2000 chars)}
```

- Every finalize step runs in a transaction with `SELECT … FOR UPDATE` on the job. It checks the uploaded object really exists in S3 (`HeadObject`, non-empty), then creates the output `MediaFile` with `UserId = job.OwnerUserId` and marks the job `Completed`.
- **Success is reported only after every step succeeds.** The finalize and loudness-result calls complete the job themselves; the worker never calls `/complete` for these job types.
- `Progress` jumps straight from 0 to 100. Conversion progress is printed locally but not reported; there is no progress endpoint (§8).

### 2.4 FFmpeg features used

| Job | Encoders / filters | Output |
|---|---|---|
| Conversion | `libmp3lame` (q 2), `flac`, `pcm_s16le`; `libx264` + `aac` (MP4 with `+faststart`, MKV); `libvpx` (VP8 1M) or `libvpx-vp9` (CRF 32) + `libopus` (WebM) | `output.{fmt}` |
| Audio graft | `aresample=48000`, `aformat=stereo`, `concat`, `libmp3lame` 192k | `grafted.mp3` |
| Video graft | `scale/pad` to 1280×720, `fps=30`, `concat`, `libx264` medium CRF 23, `aac` 192k | `grafted.mp4` |
| Loudness | `loudnorm` (analysis pass, `-f null`) | measurements only |

`ffprobe` is used for duration, input stream checks and output validation.

---

## 3. Confirmed defects

| # | Severity | Defect | Evidence |
|---|---|---|---|
| D1 | **Blocker** | The worker cannot start on Python < 3.10 (AL2023's default `python3` is 3.9). | `import worker` on Python 3.9.25 gave `TypeError: unsupported operand type(s) for \|: 'type' and 'NoneType'` (`converter.py:16`). |
| D2 | **High** | Abandoned jobs stay `Processing` forever. `AttemptCount` is never incremented and there is no retry limit. | `ClaimJob` selected only `Status = 'Queued'`. Nothing else ever resets `Processing`. A hard-killed worker in the E2E run left its job `Processing`. |
| D3 | **High** | All workers default to the same ID, `python-worker-1`. Logs and job rows can't tell them apart. With D2 fixed, a restarted worker would also look like its own predecessor. | `config.py` default. Both of your intended workers would share it unless each was configured separately. |
| D4 | **High** (deployment) | No SIGTERM handling. `systemctl stop`, `docker stop` and reboots killed the worker mid-job with no clean-up, leaving the job stuck (D2). | Only `KeyboardInterrupt` was handled. |
| D5 | **Medium** | Job files went to the system temp directory. On AL2023 `/tmp` is a RAM-backed tmpfs, and media can be several GB. Files from a killed worker were never removed. | `tempfile.TemporaryDirectory()` with no `dir`. The E2E hard kill left its job directory behind. |
| D6 | **Medium** | A worker that lost its job (deleted, or reclaimed after D2) kept processing, and would have tried to upload and finalize. | Heartbeat 409/404 responses were only logged as warnings. The heartbeat thread also exited on any non-`requests` exception. |
| D7 | **Medium** | `MediaController.UploadMedia` never stored `FileSizeBytes`, so it was always 0. The worker therefore **silently skipped its download-size check** for every uploaded file. | The E2E database showed `FileSizeBytes = 0` for all uploads. The worker passes `fileSizeBytes or None`. |
| D8 | Low | The conversion's output `ffprobe` had no timeout, so a hung `ffprobe` would hang the job (and its heartbeats would keep it alive). | `worker.py`: the `subprocess.run(... check=True)` had no `timeout`. |
| D9 | Low | No configuration validation. A missing key or a missing ffmpeg only showed up as a repeating error loop or as failed jobs. A wrong key logged a generic "API communication error" every 5 s. | Code review. |

### Not defects (checked)

- **Duplicate claims:** prevented by row locking, verified (§5).
- **User isolation:** sources are always loaded with `m.UserId == job.OwnerUserId`, outputs are created with `UserId = job.OwnerUserId`, and S3 keys are namespaced by owner. Verified in the E2E run: all outputs belong to the uploading user.
- **Loudness safety:** the worker's gain is `min(−16 − I, −1.5 − TP)`, so the API's check `TP + gain ≤ −1.5` always holds. Silence (`I = −inf`) is rejected rather than saved; tested.
- **FFmpeg failures and timeouts** raise with the end of FFmpeg's stderr, which reaches the job's `ErrorMessage`. Conversion kills FFmpeg on timeout; `subprocess.run` kills it on any exception. Tested.

---

## 4. Changes made

### Worker (`Filo.Processing/`)

| File | Change |
|---|---|
| `converter.py` | `from __future__ import annotations` (D1). No behaviour change. |
| `config.py` | Default `FILO_WORKER_ID` is now unique per process, `python-worker-<host>-<pid>` (D3). New `FILO_WORK_DIR` with a per-worker `filo-<id>` subdirectory (D5). New `validate_configuration()` (D9): key set, URL well-formed, ffmpeg and ffprobe on PATH, work directory writable, Python ≥ 3.9, and **every encoder and filter the job types need** (a missing one is listed with the jobs it affects). Plain HTTP to a remote host is a warning, not an error. |
| `worker.py` | Job directories now live in the worker's own work directory, and its leftovers are removed at start-up (D5). The heartbeat thread now: sets "ownership lost" on a 404/409 response; the worker checks this before every upload, finalize or loudness-result call and abandons the job without reporting (D6); survives unexpected errors (D6); logs heartbeats at debug level. A `request_stop()` graceful stop (D4). The idle wait now uses an event, so stopping is immediate. A clear message for a rejected key (401) (D9). `ffprobe` timeout of 120 s (D8). `close()` also stops the loop. |
| `Filo.Processing.py` | The first SIGTERM, SIGINT or SIGBREAK finishes the current job, then exits. A second one exits immediately, and the job is then recovered by D2's reclaim (D4). Configuration is validated before start-up, with exit code 2 and a clear message on error. New `--check` option. |
| `worker.env.example` (new) | A documented example of every environment variable. |
| `tests/` (new) | `fake_filo.py`, `media_fixtures.py`, `test_media_tools.py`, `test_worker_protocol.py`, `test_config_and_signals.py` (§6). Not copied into the Docker image (the `Dockerfile` copies only `*.py` at the root). |

### API (`Filo.Api/`): no migration, no contract change

| File | Change |
|---|---|
| `Controllers/ProcessingJobsController.cs` (`ClaimJob`) | Candidates are queued jobs **or `Processing` jobs whose last heartbeat is older than `ProcessingWorker:StaleJobMinutes`** (default 5; workers heartbeat every 10 s). Each claim increments `AttemptCount`. An abandoned job that has already used `ProcessingWorker:MaxAttempts` (default 3) is marked `Failed` with an explanation, and the queue continues. Still a single `FOR UPDATE SKIP LOCKED` transaction, with the same request, the same response and the same oldest-first order (D2). |
| `Controllers/MediaController.cs` (`UploadMedia`) | Records `FileSizeBytes = file.Length` (D7). Existing rows keep 0, for which the worker skips the check as before. |

### Tests and repository housekeeping

| File | Change |
|---|---|
| `Filo.Api.Tests/ProcessingJobClaimTests.cs` (new) | 7 PostgreSQL tests. They run only when `FILO_TEST_POSTGRES` is set; each one creates and drops its own database. |
| `Filo.Api.Tests/MediaContentTypeTests.cs` | Upload test also asserts `FileSizeBytes`. |
| `.gitignore` | Ignores `Filo.Processing/worker.env`, so a filled-in key is never committed. |

**Behaviour change to note:** once this API is deployed, any job that is currently stuck in `Processing` will be picked up again the first time a worker polls. Check for such jobs first (§9).

---

## 5. Two-worker concurrency

| Question | Answer | How verified |
|---|---|---|
| Can two workers claim the same job? | **No.** The claim locks one row with `FOR UPDATE SKIP LOCKED` in a transaction, so concurrent claimers each skip rows that another has locked. | **Real PostgreSQL 18:** 8 concurrent claimers, each with its own connection, took 40 jobs with exactly 40 distinct claims. **Mutation:** with the lock removed, the same test produced 192 claims for 40 jobs and failed. |
| Shared queue across all users? | Yes. The claim is global and oldest-first; the user only matters for which files a job may use. | Code, plus the E2E run. |
| Unique identities | Now unique by default. Production should set stable names (`ec2-worker-1`, `ec2-worker-2`). | Unit test; the E2E run used two IDs. |
| Can two processes run on one machine? | Yes. Each has its own work subdirectory, HTTP sessions and FFmpeg processes; nothing is shared but the API. | E2E: two processes ran jobs at the same time on one machine; a fake-API test did the same with 6 jobs. |
| Crashed-worker recovery | Reclaimed after the stale timeout; `AttemptCount` increases; failed after 3 attempts. A worker that was only stalled is refused when it calls back (409). | PostgreSQL tests; E2E hard-kill test. |
| Retry of *failed* jobs | Not automatic, deliberately: a worker-reported failure (bad input, an FFmpeg error) would fail again. Only *abandoned* jobs are retried. | Design decision; see §8. |
| Subprocess clean-up | FFmpeg is killed on timeout or on any Python exception, and temporary directories are removed. **But on a hard kill of the Python process, FFmpeg is not killed with it on Windows**, as observed in the E2E run. On Linux under systemd, the default `KillMode=control-group` kills the whole group; Chunk 2 must keep that. | E2E; documented in §7. |

---

## 6. Test results

**Environment:** Windows 11; FFmpeg 2026-08-23 essentials build (all required encoders present); Python 3.9.25 and 3.11.15 in disposable virtualenvs in the scratch directory. The worker needs only `requests`; the 3.11 venv also had `moto[server]` 5.1.4 (which brings `boto3`) for the end-to-end S3 emulator, a test tool and not a worker dependency.; .NET SDK 10.0.401; a disposable PostgreSQL 18 cluster (scratch directory, 127.0.0.1 only, trust authentication). No AWS, no production database, no production credentials.

### 6.1 Python worker suite: `python -m unittest discover -s tests` (from `Filo.Processing/`)

| Interpreter | Result |
|---|---|
| Python 3.11.15 | **47 passed**, 0 failed |
| Python 3.9.25 | **47 passed**, 0 failed (before the fix, the worker could not even be imported) |

Coverage, mapped to the requested scenarios:
- **1 — audio graft:** MP3 + WAV with different sample rates and channel counts; the result is one MP3 of the expected 3 s.
- **2 — conversion:** all 7 formats/codecs, with the codec of each output verified by ffprobe.
- **3 — loudness:** a finite measurement, and a gain that satisfies the API's true-peak rule.
- **4 — completion and registration:** via the fake API, including the output key `processed/{user}/{job}/…` and the `Content-Type` of the upload.
- **5 — FFmpeg failures:** a corrupt input, a missing audio stream, a timeout, silence.
- **6 — invalid or missing inputs:** a missing file, an unsupported format or codec, a missing graft source (409), a single-input graft.
- **7 — API and S3 failures:** S3 GET 403, S3 PUT 500, API 500 on finalize, the API unreachable, a rejected key (401).
- **8 — two worker processes:** 6 jobs, each claimed once, and both workers took some.
- **9 — interruption:**
  - a hard-killed worker process leaves the job for recovery;
  - a restart removes the killed run's leftover files;
  - a graceful stop finishes the current job and claims no more;
  - an idle worker stops in under 2 s;
  - the second-signal escalation works.
- **10 — temporary-file clean-up:** verified empty after every success and every failure path.
- **Configuration:** a missing key, a bad URL, missing tools or work directory, missing encoders, plain-HTTP warnings, unique default IDs.

Mutation checks: disabling the ownership guard, or the start-up clean-up, makes the corresponding tests fail.

### 6.2 API: `dotnet test Filo.Api.Tests`

| Run | Result |
|---|---|
| Default (no PostgreSQL) | 54 passed, 7 skipped (the PostgreSQL tests) |
| `FILO_TEST_POSTGRES=Host=127.0.0.1;Port=55433;Username=postgres` | **61/61 passed**, including all 7 PostgreSQL claim tests. No per-test databases were left behind. |

The PostgreSQL tests cover:
- concurrent claims with no duplicates (40 jobs, 8 claimers);
- oldest-first order;
- an active job is not reclaimed;
- an abandoned job is reclaimed (`AttemptCount` 2) and the old worker's late heartbeat and complete calls are refused;
- an exhausted job is failed while the queue continues;
- completed, failed and canceled jobs are never reclaimed;
- a wrong key gets 401.

### 6.3 Local end-to-end: real API + real PostgreSQL + two real workers

**Setup:**
- The real `Filo.Api` ran locally under a non-Development environment (`LocalE2E`), so `appsettings.Development.json` and user secrets were not loaded.
- The database was a disposable PostgreSQL with all migrations applied through `dotnet ef database update`.
- S3 was a local **moto** emulator (scratch virtualenv only, not a project dependency).
- The AWS SDK had dummy keys, no shared credential or config files, and EC2 metadata disabled, so it could not reach AWS.
- Two worker processes ran from `Filo.Processing.py --run` (`e2e-worker-1`, `e2e-worker-2`), with real FFmpeg.
- **Safety gate:** before any worker started, the driver verified that every upload was in the emulator and that pre-signed URLs pointed at it.

**Result: 31/31 checks passed** (driver output, abridged):

```
PASS audio graft: Completed / claimed once / output registered and playable  [audio/mpeg, mp3]
PASS video graft: Completed / claimed once / output registered and playable  [video/mp4, h264 + aac]
PASS graft missing audio: Failed  [Source has no audio stream: …]
PASS convert mp4->mp3, mp4->webm vp8, mp3->flac: Completed / claimed once / playable
PASS loudness: Completed  [gain=6.25 dB persisted and returned by the playback endpoint]
PASS outputs belong to the uploading user
PASS both workers took jobs from the shared queue  [e2e-worker-1, e2e-worker-2]
PASS abandoned job reclaimed and completed by the other worker  [attempts=2, after 143 s]
PASS graceful stop exits cleanly  [exit=0]  · survivor left no temporary files
PASS killed worker's leftovers removed on restart
31/31 checks passed
```

The recovery test (scenario 9, against the real API) ran like this:
1. A long VP9 conversion was started, and the worker running it was **hard-killed** while FFmpeg was encoding.
2. After the stale timeout (set to 1 minute for the test), the other worker reclaimed the job (`AttemptCount` 2), re-ran it and finished it.
3. The killed worker's restart removed its leftover files. The log shows `Removing 1 leftover item(s)`.

`FileSizeBytes` was recorded correctly for every upload (e.g. 37,780,064 bytes for the 40 s clip). The worker's download-size check therefore ran and passed.

**Observation, not a pass/fail check:** on Windows, the FFmpeg child process **kept running after its worker was hard-killed** (one orphan, which the driver then killed). On Linux, systemd's default `KillMode=control-group` kills the whole group, so Chunk 2 must keep that setting (§7.4).

**Harness workarounds (test-only, in the scratch directory, not in Filo code):**

1. **HTTPS scheme.** The AWS SDK signs pre-signed URLs as `https://` even with an `http://` endpoint, and moto serves only HTTP. A `sitecustomize.py` shim, loaded only by the test processes, rewrote just the emulator's `https://127.0.0.1:5005` to `http://`. Real S3 is HTTPS, so production needs nothing like this.
2. **Chunked uploads.** moto stored the .NET SDK v4's `aws-chunked` upload framing (`chunk-signature=…` lines and an `x-amz-checksum-crc32` trailer) as object content, which corrupted the files. Real S3 decodes this. The driver re-wrote each uploaded object with its original bytes and **verified they were byte-identical** before starting the workers.
   - An earlier run without this repair is useful evidence in itself. The worker failed those jobs **cleanly**, recording FFmpeg's error, rather than registering bad output.
   - That run is also where D7 showed up: without a recorded size, the worker could not detect the corruption.
3. **Numeric status.** The job-status endpoint returns `Status` as a number. The driver maps it, as the MAUI app already does.

**Earlier attempts (both failed, both due to the harness):**
- The first attempt failed on point 1, and every job was failed cleanly with the TLS error.
- The second failed on point 2: corrupt inputs, failed with FFmpeg errors.

Neither was a worker defect, and both are reported here for completeness.

### 6.4 Not tested

| Item | Why |
|---|---|
| Anything on AWS (real S3, Elastic Beanstalk, Amazon Linux 2023, IAM) | Not allowed in Chunk 1. The worker never touches AWS directly, but real S3 behaviour, the pre-signed URL host and scheme, and IAM are first verified in Chunk 2. |
| Amazon Linux 2023 itself (tmpfs `/tmp`, a static FFmpeg build, systemd behaviour) | No AL2023 machine was available. Python 3.9 compatibility was tested with the same Python version. |
| Very large media (GB-scale), long jobs, and memory and disk limits | Only synthetic files of a few seconds to 40 s were used. Resource figures in §7.4 are estimates. |
| The existing manual scripts (`test_*.py`, `processor_test.py`) | They need a live API and real job IDs, and one overwrites tracked files. |
| The MAUI app | Out of scope (Chunk 3). |

---

## 7. Deployment prerequisites (for Chunk 2)

### 7.1 Software

| Requirement | Notes |
|---|---|
| **Python ≥ 3.9** (3.11 recommended) | AL2023: `dnf install python3.11 python3.11-pip`. Its default `python3` (3.9) now works too, but newer is preferable. |
| `requests>=2.32,<3` | From `requirements.txt`; install it into a virtualenv. |
| **FFmpeg + FFprobe** with `libmp3lame`, `libx264`, `libvpx`, `libvpx-vp9`, `libopus`, `aac`, `flac`, `pcm_s16le` and the `loudnorm`/`concat`/`aresample` filters | **AL2023 has no FFmpeg package** (and no EPEL or RPM Fusion). Use a static Linux x86-64 build that includes these libraries, or the existing Docker image (Debian `ffmpeg`, which has them). After installing, run **`python Filo.Processing.py --check`**: it lists any missing encoder and the jobs it would break. |

### 7.2 Configuration

| Variable | Value |
|---|---|
| `FILO_API_URL` | The production API base URL. **https**, unless the worker runs on the same host or a private network. |
| `FILO_WORKER_KEY` | Equals the API's `ProcessingWorker__ApiKey`. **Check this is set in the Elastic Beanstalk environment**; without it the API rejects every worker. Store it in Secrets Manager / SSM or the EB environment, not in the repository. |
| `FILO_WORKER_ID` | `ec2-worker-1`, `ec2-worker-2` (stable and unique). |
| `FILO_WORK_DIR` | A directory on a real disk, e.g. `/var/lib/filo-worker`, owned by the worker's user. **Not `/tmp`.** |
| API (optional) | `ProcessingWorker__StaleJobMinutes` (default 5) and `ProcessingWorker__MaxAttempts` (default 3). |

### 7.3 Permissions

- **Worker:** no AWS credentials and no IAM role are needed; it only uses pre-signed URLs and the worker key. It needs outbound HTTPS to the API and to S3.
- **API role:** must be allowed `s3:GetObject` on `users/*` and `processed/*` (pre-signed downloads and `HeadObject` on outputs) and `s3:PutObject` on `processed/*` (pre-signed output uploads).
  - The repository's `deploy/iam-s3-policy.json` grants Get/Put only on `users/*`.
  - Production jobs 19–21 did complete, so the live role must allow more than the file shows.
  - Compare the live policy before relying on it.

### 7.4 Process management (suggested systemd unit; not installed)

```ini
[Unit]
Description=Filo processing worker %i
After=network-online.target
Wants=network-online.target

[Service]
User=filo-worker
WorkingDirectory=/opt/filo-worker
EnvironmentFile=/etc/filo-worker/worker-%i.env
ExecStart=/opt/filo-worker/venv/bin/python Filo.Processing.py --run
Restart=always
RestartSec=10
# The first SIGTERM finishes the current job; give it time, then systemd
# kills the whole control group (worker + FFmpeg). The job is reclaimed.
KillSignal=SIGTERM
KillMode=control-group
TimeoutStopSec=900

[Install]
WantedBy=multi-user.target
```

- **Start:** `systemctl enable --now filo-worker@1 filo-worker@2`.
- **Stop or restart:** `systemctl stop` or `systemctl restart`. A graceful stop finishes the current job. If the stop times out, the job is reclaimed after the stale timeout.
- **Check:** `journalctl -u filo-worker@1 -f`, and `--check` before the first start.

### 7.5 Resources (estimates, not measured on AWS)

- **CPU:** encoding dominates. The x264 *medium* preset for video grafts and VP9 for WebM use several cores, and VP9 is slow. **Two workers can saturate a 2-vCPU instance** and slow the API on the same host. Audio-only work is light.
- **RAM:** FFmpeg typically uses 100–500 MB per job at 720p. Downloads are streamed to disk, not held in memory.
- **Disk:** each job needs **all of its inputs plus its output** in `FILO_WORK_DIR`.
  - A graft may have 20 sources, and the API accepts 6 GB uploads, so the worst case is tens of GB.
  - The default 8 GB EBS root volume of an EB instance is not enough for large media.
- **One or two workers on one instance?**
  - **Two only on ≥ 4 vCPU / 8 GB** with a dedicated data volume.
  - On a smaller instance shared with the API, run **one** worker, or run the workers on a separate instance (the worker needs no AWS credentials, so separation is easy).

### 7.6 Local development vs. Amazon Linux 2023

| | Local (Windows) | AL2023 |
|---|---|---|
| `python3` | 3.14 / venv | 3.9 default; 3.11 via `dnf` |
| FFmpeg | gyan.dev essentials build | No package; use a static build or Docker |
| Temporary files | `%TEMP%` (on disk) | `/tmp` is tmpfs (RAM) → set `FILO_WORK_DIR` |
| Stop signal | Ctrl+C / Ctrl+Break | SIGTERM from systemd |
| Hard kill | FFmpeg child survives (observed) | Killed with the cgroup (`KillMode=control-group`) |
| API URL | `https://localhost:7038` (dev certificate) | The public https URL, or a local/private one |

---

## 8. Remaining problems and decisions

1. **Where the worker runs (decision).** On the EB instance itself it is lost or replaced whenever EB replaces the instance, and it competes with the API for CPU. EB also has no first-class "extra process" support for .NET, so it would have to be installed with platform hooks. A small separate EC2 instance (or a container) is simpler to reason about. The worker needs no AWS credentials, which makes a separate host easy.
2. **Pending production jobs 22 and 23.** They will be processed by the first worker that starts. Decide beforehand whether you still want them; if not, cancel them in the database (not done here).
3. **Jobs stuck in `Processing` in production** (if any) will be reclaimed by the new claim logic once it is deployed. Run `SELECT * FROM "ProcessingJobs" WHERE "Status" = 'Processing'` before deploying the API.
4. **No progress reporting.** `Progress` jumps from 0 to 100, and the app can't show how far a job has got. That needs a new endpoint (an API change), so it is out of scope here.
5. **Graft source URLs expire after 30 minutes**, and sources are downloaded one after another. Twenty very large sources over a slow link could outlast them, and a later download would get 403 and the job would fail cleanly. Suspected only, not reproduced. A possible fix is to request the URLs again per file.
6. **Orphaned output objects.** If an upload succeeds but finalize fails, the `processed/…` object stays in S3 with no record. This is rare and harmless, but not cleaned up.
7. **Failed jobs are never retried automatically** (by design, see §5). The user has to queue the job again.
8. **The existing manual scripts** in `Filo.Processing/` (`test_*.py`) look like tests but call a live API. Consider moving them to `scripts/` so nobody runs them against production by accident. `test_converter.py` overwrites tracked files in `conversion_tests/`.
9. **App UX (Chunk 3).** The grafting page queues a job and never shows its status, so jobs that never ran (22 and 23) failed silently from the user's point of view. Nothing here suggests the grafting page itself caused the earlier crash. It catches errors around its one API call. Its drag-and-drop reordering (`ObservableCollection.Move` on a `CollectionView`) is a plausible Windows crash area to test first.
10. **`deploy/DEPLOYMENT.md` describes a Docker Compose deployment that includes the worker**, but production runs on Elastic Beanstalk without it. The documentation and reality diverged.

---

## 9. Chunk 2 recommendations

1. **Decide the host** (§8.1). Recommended: a separate small EC2 instance (e.g. 2 vCPU / 4 GB with one worker, or 4 vCPU / 8 GB with two) with an EBS data volume for `FILO_WORK_DIR`. The alternative is the EB instance, but only if it is sized up and given a data volume.
2. **Deploy the API changes from Chunk 1 first** (stale-job recovery, `FileSizeBytes`), after the checks in §8.2–8.3. **No migration is needed.**
3. **Confirm `ProcessingWorker__ApiKey` is set in EB**, and generate a strong key if not.
4. **Compare the live IAM policy** with §7.3.
5. **Install Python 3.11, the venv, a static FFmpeg and the worker code**, then run `python Filo.Processing.py --check` on the host.
6. **Install the systemd unit** (§7.4) with one env file per worker. Start **one** worker, queue a small audio graft, watch the logs, then decide on the second.
7. **Smoke-test with disposable media**:
   - one job of each type;
   - a `systemctl restart` during a long job, to confirm it is reclaimed and finished.
8. **Logs:** journald, optionally forwarded to CloudWatch.

---

## 10. Final status

| | Implemented | Verified locally | Verified in production |
|---|---|---|---|
| Python 3.9 compatibility (D1) | ✅ | ✅ full suite on 3.9.25 | ❌ |
| Abandoned-job recovery + retry limit (D2) | ✅ | ✅ PostgreSQL tests + E2E | ❌ |
| Unique worker IDs (D3) | ✅ | ✅ | ❌ |
| Graceful SIGTERM stop (D4) | ✅ | ✅ signal test (SIGTERM raised in-process), process test (Ctrl+Break) | ❌ (systemd SIGTERM untested) |
| Disk work directory + crash clean-up (D5) | ✅ | ✅ | ❌ |
| Lost-ownership guard (D6) | ✅ | ✅ | ❌ |
| `FileSizeBytes` recorded (D7) | ✅ | ✅ unit + E2E | ❌ |
| ffprobe timeout (D8), config validation (D9) | ✅ | ✅ | ❌ |
| Conversion / grafting / loudness processing | (existing) | ✅ real FFmpeg; E2E through the real API | ❌ |
| Two-worker shared queue | (existing claim + fixes) | ✅ PostgreSQL concurrency test + E2E with 2 processes | ❌ |
| Worker deployed to AWS | ❌ (Chunk 2) | n/a | ❌ |

**Production was not modified in any way during this chunk.**
