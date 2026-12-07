"""ASGI team chat application. Platform authentication is supplied externally."""

from .app import create_app

__all__ = ["create_app"]
