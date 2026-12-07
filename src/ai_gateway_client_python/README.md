# Python AI Gateway client

Python 3.12+ asynchronous counterpart of `AiGateway.Client`. See
`../../docs/python.md` in the repository for reproducible local wheel builds,
installation, authentication boundaries, examples and parity limits.

```python
from ai_gateway_client import AiGatewayClient, AiGatewayMessage

async def example(url, model):
    async with AiGatewayClient() as client:
        reply = await client.complete(url, model, "Give one garden tip.")
        return reply.content, reply.finish_reason
```

Omitted `client_id` uses only the existing Azure CLI account. Explicit
`client_id="GUID"` selects only that attached UAMI; `None` is invalid, not a
fallback. Both forms accept a sequence of `AiGatewayMessage` instead of a
prompt. Catch `AiGatewayError` and inspect `status_code`/`code` for real HTTP 403.
Cancel the awaiting task for cancellation. No automatic inference retries.
