
import logging
import threading
import time

import requests

import json
import shutil
import subprocess
import tempfile
from pathlib import Path

from downloader import download_media
from converter import convert_media
from uploader import upload_media
from normalizer import analyze_loudness, calculate_normalization_gain
from grafter import graft_media

from api_client import FiloApiClient
from config import WORKER_ID, worker_work_dir


POLL_INTERVAL = 5
HEARTBEAT_INTERVAL = 10

logger = logging.getLogger(__name__)


class JobOwnershipLost(RuntimeError):
    """
    The API no longer lists this worker as the job's owner (the job was
    deleted, or reclaimed after this worker stopped sending heartbeats).
    Uploading or finalizing would conflict with the new owner.
    """


class ProcessingWorker:
    def __init__(self):
        self.api = FiloApiClient()
        self.running = False

        # Set by request_stop(): finish the current job, claim no more.
        self._stop_requested = threading.Event()

        # Set by the heartbeat thread when the API rejects this worker's
        # claim on the current job (HTTP 404/409).
        self._ownership_lost = threading.Event()

        self.work_dir = worker_work_dir()
        self._prepare_work_dir()

    def _prepare_work_dir(self):
        """
        Creates this worker's job directory and removes anything a previous
        run of the same worker left behind (e.g. after a crash or a hard
        kill, when the temporary directories could not be cleaned up).
        Only this worker's own directory is touched.
        """
        if self.work_dir.exists():
            leftovers = list(self.work_dir.iterdir())

            if leftovers:
                logger.warning(
                    "Removing %s leftover item(s) from %s",
                    len(leftovers),
                    self.work_dir
                )

            for item in leftovers:
                if item.is_dir():
                    shutil.rmtree(item, ignore_errors=True)
                else:
                    item.unlink(missing_ok=True)

        self.work_dir.mkdir(parents=True, exist_ok=True)

    def _job_directory(self, job_id):
        """A temporary directory for one job, removed when the job ends."""
        return tempfile.TemporaryDirectory(
            prefix=f"job-{job_id}-",
            dir=self.work_dir
        )

    def _ensure_owned(self, job_id):
        """Stops a job before it writes results it no longer owns."""
        if self._ownership_lost.is_set():
            raise JobOwnershipLost(
                f"Job {job_id} is no longer assigned to {WORKER_ID}; "
                "its result was not uploaded or registered."
            )

    def request_stop(self):
        """
        Graceful shutdown: the current job (if any) runs to completion and
        no further jobs are claimed.
        """
        if not self._stop_requested.is_set():
            logger.info(
                "Shutdown requested; finishing the current job first."
            )

        self._stop_requested.set()
        self.running = False

    @property
    def stop_requested(self):
        return self._stop_requested.is_set()

    def send_heartbeats(self, job_id, stop_event):
        """
        Sends heartbeats independently while a job is running.
        Uses a separate API client for this thread.
        """
        client = None

        try:
            client = FiloApiClient()

            while not stop_event.wait(HEARTBEAT_INTERVAL):
                try:
                    client.heartbeat(job_id)
                    logger.debug(
                        "Heartbeat sent for job %s", job_id
                    )

                except requests.HTTPError as error:
                    status = getattr(error.response, "status_code", None)

                    if status in (404, 409):
                        # The job was deleted or reclaimed: it is no
                        # longer ours. Stop before uploading/finalizing.
                        logger.error(
                            "Job %s is no longer assigned to this worker "
                            "(HTTP %s); it will be abandoned.",
                            job_id,
                            status
                        )
                        self._ownership_lost.set()
                        return

                    logger.warning(
                        "Heartbeat failed for job %s: %s",
                        job_id,
                        error
                    )

                except Exception as error:
                    # A temporary network or API problem. Keep trying:
                    # without heartbeats the API would eventually treat
                    # the job as abandoned and give it to another worker.
                    logger.warning(
                        "Heartbeat failed for job %s: %s",
                        job_id,
                        error
                    )

        except Exception:
            logger.exception(
                "Heartbeat thread stopped unexpectedly."
            )

        finally:
            if client is not None:
                client.close()

    
    
    def process_job(self, job):
        job_id = job["processingJobId"]
        job_type = job["jobType"]

        if job_type == "LoudnessAnalysis":
            return self.process_loudness_analysis(job)

        if job_type == "MediaGrafting":
            return self.process_media_grafting(job)

        if job_type != "Conversion":
            raise ValueError(
                f"Unsupported processing job type: {job_type}"
            )


        parameters = job["parametersJson"]

        if isinstance(parameters, str):
            parameters = json.loads(parameters)

        target_format = parameters["TargetFormat"].lower()
        video_codec = parameters.get("VideoCodec")

        logger.info(
            "Processing job %s: %s (%s)",
            job_id,
            target_format,
            video_codec or "default"
        )

        source = self.api.get_job_source(job_id)

        with self._job_directory(job_id) as directory:
            folder = Path(directory)

            source_extension = (
                Path(source["originalFileName"]).suffix or ".bin"
            )

            input_path = folder / f"input{source_extension}"
            output_path = folder / f"output.{target_format}"

            logger.info("Downloading source for job %s", job_id)

            download_media(
                source["downloadUrl"],
                input_path,
                source["fileSizeBytes"] or None
            )

            
            logger.info("Converting job %s", job_id)


            convert_media(
                str(input_path),
                str(output_path),
                target_format,
                video_codec
            )

            logger.info("Validating output for job %s", job_id)

            probe = subprocess.run(
                [
                    "ffprobe",
                    "-v", "error",
                    "-show_entries",
                    "stream=codec_name,codec_type",
                    "-of", "json",
                    str(output_path)
                ],
                capture_output=True,
                text=True,
                check=True,
                timeout=120
            )

            streams = json.loads(probe.stdout).get("streams", [])

            if not streams:
                raise RuntimeError(
                    "Converted file contains no media streams."
                )

            if target_format in {"mp4", "webm", "mkv"}:
                videos = [
                    stream for stream in streams
                    if stream.get("codec_type") == "video"
                ]

                if not videos:
                    raise RuntimeError(
                        "Video conversion produced no video stream."
                    )

                expected_codec = {
                    "h264": "h264",
                    "h265": "hevc",
                    "vp8": "vp8",
                    "vp9": "vp9",
                    "av1": "av1"
                }.get(video_codec or (
                    "vp9" if target_format == "webm" else "h264"
                ))

                if expected_codec and not any(
                    stream.get("codec_name") == expected_codec
                    for stream in videos
                ):
                    raise RuntimeError(
                        f"Expected video codec {expected_codec} "
                        "was not found in the output."
                    )

            else:
                if not any(
                    stream.get("codec_type") == "audio"
                    for stream in streams
                ):
                    raise RuntimeError(
                        "Audio conversion produced no audio stream."
                    )

            logger.info(
                "Preparing upload for job %s",
                job_id
            )

            self._ensure_owned(job_id)
            upload = self.api.prepare_output_upload(job_id)

            logger.info("Uploading output for job %s", job_id)

            upload_media(
                upload["uploadUrl"],
                output_path,
                upload["contentType"]
            )

            logger.info("Finalizing job %s", job_id)

            self._ensure_owned(job_id)
            result = self.api.finalize_output(job_id)

            logger.info(
                "Job %s completed. Output MediaFileId: %s",
                job_id,
                result["outputMediaFileId"]
            )

        return True


    
    def process_media_grafting(self, job):
        job_id = job["processingJobId"]

        parameters = job["parametersJson"]

        if isinstance(parameters, str):
            parameters = json.loads(parameters)

        media_type = parameters["MediaType"]

        logger.info(
            "Starting %s grafting job %s",
            media_type,
            job_id
        )

        sources = self.api.get_grafting_sources(job_id)

        if len(sources) < 2:
            raise ValueError(
                "Grafting requires at least two source files."
            )

        with self._job_directory(job_id) as directory:
            folder = Path(directory)
            input_paths = []

            for index, source in enumerate(sources):
                extension = (
                    Path(source["originalFileName"]).suffix or ".bin"
                )

                input_path = folder / f"input_{index}{extension}"

                logger.info(
                    "Downloading graft source %s/%s",
                    index + 1,
                    len(sources)
                )

                download_media(
                    source["downloadUrl"],
                    input_path,
                    source["fileSizeBytes"] or None
                )

                input_paths.append(input_path)

            extension = (
                "mp3" if media_type == "audio" else "mp4"
            )

            output_path = folder / f"grafted.{extension}"

            logger.info(
                "Combining %s sources for job %s",
                len(input_paths),
                job_id
            )

            graft_media(
                input_paths,
                output_path,
                media_type
            )

            logger.info(
                "Preparing graft output upload for job %s",
                job_id
            )

            self._ensure_owned(job_id)
            upload = self.api.prepare_grafting_upload(job_id)

            logger.info(
                "Uploading grafted output for job %s",
                job_id
            )

            upload_media(
                upload["uploadUrl"],
                output_path,
                upload["contentType"]
            )

            logger.info(
                "Finalizing grafting job %s",
                job_id
            )

            self._ensure_owned(job_id)
            result = self.api.finalize_grafting(job_id)

            logger.info(
                "Grafting job %s completed. Output MediaFileId: %s",
                job_id,
                result["outputMediaFileId"]
            )

        return True

    
    def process_loudness_analysis(self, job):
        job_id = job["processingJobId"]

        logger.info(
            "Starting loudness analysis for job %s",
            job_id
        )

        source = self.api.get_job_source(job_id)

        with self._job_directory(job_id) as directory:
            folder = Path(directory)

            source_extension = (
                Path(source["originalFileName"]).suffix or ".bin"
            )

            input_path = folder / f"input{source_extension}"

            logger.info(
                "Downloading media for loudness analysis: %s",
                job_id
            )

            download_media(
                source["downloadUrl"],
                input_path,
                source["fileSizeBytes"] or None
            )

            logger.info(
                "Analyzing loudness for job %s",
                job_id
            )

            measurements = analyze_loudness(str(input_path))

            gain_db = calculate_normalization_gain(measurements)

            logger.info("Measurements: %s", measurements)
            logger.info("Estimated output true peak: %.2f dBTP",measurements["true_peak_dbfs"] + gain_db)

            logger.info(
                "Loudness results for job %s: %.2f LUFS, gain %.2f dB",
                job_id,
                measurements["integrated_lufs"],
                gain_db
            )

            self._ensure_owned(job_id)
            result = self.api.save_loudness_result(
                job_id,
                measurements,
                gain_db
            )

            logger.info(
                "Loudness analysis completed for job %s",
                job_id
            )

        return True

    
    def execute_job(self, job):
        job_id = job["processingJobId"]

        self._ownership_lost.clear()
        stop_event = threading.Event()

        heartbeat_thread = threading.Thread(
            target=self.send_heartbeats,
            args=(job_id, stop_event),
            daemon=True
        )

        heartbeat_thread.start()

        try:
            finalized = self.process_job(job)

            if not finalized:
                self.api.complete_job(job_id)

            logger.info("Job %s finished successfully", job_id)

        except JobOwnershipLost as error:
            # Another worker (or nobody, if the job was deleted) owns it
            # now; a failure report would be rejected and is not ours.
            logger.error("%s", error)

        except Exception as error:
            logger.exception("Processing failed for job %s", job_id)

            try:
                self.api.fail_job(job_id, str(error))
                logger.warning("Job %s marked Failed", job_id)
            except requests.RequestException:
                logger.exception(
                    "Unable to report failure for job %s",
                    job_id
                )

        finally:
            stop_event.set()
            heartbeat_thread.join()


    def run_once(self):
        """
        Claims and handles one queued job.
        Returns False when the queue is empty.
        """
        job = self.api.claim_job()

        if job is None:
            logger.debug("No queued jobs available.")
            return False

        self.execute_job(job)
        return True

    def run_forever(self):
        """
        Continuously polls the API until stopped.
        """
        self.running = True

        logger.info(
            "Filo processing worker started: %s (work dir %s)",
            WORKER_ID,
            self.work_dir
        )

        try:
            while not self._stop_requested.is_set():
                try:
                    processed = self.run_once()

                    if not processed:
                        # Returns early when a stop is requested.
                        self._stop_requested.wait(POLL_INTERVAL)

                except requests.HTTPError as error:
                    status = getattr(error.response, "status_code", None)

                    if status == 401:
                        logger.error(
                            "The API rejected the worker key (HTTP 401). "
                            "FILO_WORKER_KEY must equal the API's "
                            "ProcessingWorker:ApiKey."
                        )
                    else:
                        logger.error(
                            "API communication error: %s",
                            error
                        )

                    self._stop_requested.wait(POLL_INTERVAL)

                except requests.RequestException as error:
                    logger.error(
                        "API communication error: %s",
                        error
                    )

                    self._stop_requested.wait(POLL_INTERVAL)

                except Exception:
                    logger.exception(
                        "Unexpected worker error."
                    )

                    self._stop_requested.wait(POLL_INTERVAL)

        except KeyboardInterrupt:
            logger.info("Worker shutdown requested.")

        finally:
            self.running = False
            self.api.close()

            logger.info("Worker stopped.")

    def close(self):
        self.running = False
        self._stop_requested.set()
        self.api.close()
