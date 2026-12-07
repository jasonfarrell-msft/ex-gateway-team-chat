"""One-call asynchronous text inference against a trusted Azure AI Gateway."""

from .client import (
    AiGatewayClient,
    AiGatewayCompletion,
    AiGatewayError,
    AiGatewayMessage,
    GatewayAuthenticationError,
)

__all__ = [
    "AiGatewayClient", "AiGatewayCompletion", "AiGatewayError",
    "AiGatewayMessage", "GatewayAuthenticationError",
]
