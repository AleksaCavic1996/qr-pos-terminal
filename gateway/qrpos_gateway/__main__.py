"""python -m qrpos_gateway"""
import uvicorn

from .app import create_app

if __name__ == "__main__":
    # Loopback only: the status endpoints are for the person at this PC.
    uvicorn.run(create_app(), host="127.0.0.1", port=8787, log_level="warning")
