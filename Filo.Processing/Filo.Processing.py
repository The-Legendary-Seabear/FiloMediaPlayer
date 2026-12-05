import argparse
import logging
import signal
import sys

from config import API_BASE_URL, WORKER_ID, validate_configuration
from worker import ProcessingWorker


logger = logging.getLogger("filo.worker")


def install_signal_handlers(worker):
    """
    First SIGTERM/SIGINT (systemctl stop, docker stop, Ctrl+C): finish the
    current job, then exit. A second signal exits immediately; the job is
    then left "Processing" and the API hands it to a worker again once its
    heartbeats stop (see ProcessingJobsController.ClaimJob).
    """
    def handle(signum, frame):
        if worker.stop_requested:
            logger.warning("Second stop signal: exiting immediately.")
            raise KeyboardInterrupt

        logger.info(
            "Received %s. Finishing the current job before exiting; "
            "send the signal again to stop immediately.",
            signal.Signals(signum).name
        )
        worker.request_stop()

    signals = [signal.SIGTERM, signal.SIGINT]

    # Windows delivers Ctrl+Break as SIGBREAK.
    if hasattr(signal, "SIGBREAK"):
        signals.append(signal.SIGBREAK)

    for sig in signals:
        signal.signal(sig, handle)


def main():
    parser = argparse.ArgumentParser(
        description="Filo background media processing worker"
    )

    parser.add_argument(
        "--once",
        action="store_true",
        help="Claim and process at most one queued job."
    )

    parser.add_argument(
        "--run",
        action="store_true",
        help="Continuously poll for processing jobs."
    )

    parser.add_argument(
        "--check",
        action="store_true",
        help="Validate the configuration and exit."
    )

    args = parser.parse_args()

    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(message)s"
    )

    if not args.once and not args.run and not args.check:
        parser.print_help()
        return 0

    problems, warnings = validate_configuration()

    for warning in warnings:
        logger.warning("Configuration: %s", warning)

    if problems:
        for problem in problems:
            logger.error("Configuration: %s", problem)

        logger.error("Worker not started: fix the configuration above.")
        return 2

    logger.info("Worker %s using API %s", WORKER_ID, API_BASE_URL)

    if args.check:
        logger.info("Configuration OK.")
        return 0

    worker = ProcessingWorker()

    try:
        if args.once:
            worker.run_once()
        else:
            install_signal_handlers(worker)
            worker.run_forever()

    except KeyboardInterrupt:
        logger.info("Worker interrupted.")

    finally:
        if args.once:
            worker.close()

    return 0


if __name__ == "__main__":
    sys.exit(main())
