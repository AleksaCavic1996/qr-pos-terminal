"""The gateway process: the control loop plus two read-only HTTP endpoints for looking inside."""
from __future__ import annotations

import logging
from contextlib import asynccontextmanager

from fastapi import FastAPI

from .api_client import ApiClient
from .config import Settings
from .controller import Controller
from .link import SerialLink
from .outbox import Outbox


def create_app(settings: Settings | None = None) -> FastAPI:
    settings = settings or Settings.load()

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        logging.basicConfig(level=logging.INFO, format="%(asctime)s %(name)s %(message)s")
        logging.getLogger("httpx").setLevel(logging.WARNING)   # one line per poll is noise
        api = ApiClient(settings.api_base_url, settings.terminal_id, settings.terminal_secret)
        outbox = Outbox(settings.outbox_path)
        link = SerialLink(settings.serial_port)
        controller = Controller(link, api, outbox, settings)
        link.set_button_handler(controller.on_button)
        link.set_scan_handler(controller.on_scan)
        app.state.controller = controller
        app.state.link = link
        link.start()
        controller.start()
        try:
            yield
        finally:
            controller.stop()
            link.stop()
            api.close()

    app = FastAPI(title="QR POS gateway", lifespan=lifespan, docs_url=None, redoc_url=None)

    @app.get("/health")
    def health() -> dict:
        return {"status": "ok"}

    @app.get("/status")
    def status() -> dict:
        """Terminal link, API reachability and queued cancellations. No secrets."""
        return app.state.controller.status()

    @app.get("/status/screen")
    def screen() -> dict:
        """Asks the terminal to decode the QR code from its own frame buffer: a way to check
        what is really on the screen without looking at it."""
        answer = app.state.link.screen_check()
        return {"answered": answer is not None, "screen": (answer or {}).get("scr"), "qr": (answer or {}).get("qr")}

    return app
