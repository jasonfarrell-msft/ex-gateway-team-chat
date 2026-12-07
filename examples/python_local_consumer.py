"""Use the locally installed wheel, not a checkout-relative import."""

import argparse
import asyncio

from ai_gateway_client import AiGatewayClient


async def main():
    parser = argparse.ArgumentParser(description="One AI Gateway inference; normal charges apply.")
    parser.add_argument("gateway_url")
    parser.add_argument("model")
    parser.add_argument("prompt")
    parser.add_argument("--client-id", help="Exact attached UAMI; omit to use Azure CLI only.")
    args = parser.parse_args()
    async with AiGatewayClient() as client:
        if args.client_id is None:
            reply = await client.complete(args.gateway_url, args.model, args.prompt)
        else:
            reply = await client.complete(
                args.gateway_url, args.model, args.prompt, client_id=args.client_id,
            )
        print(reply.content)
        print(f"Finish reason: {reply.finish_reason}")


if __name__ == "__main__":
    asyncio.run(main())
