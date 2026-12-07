# Python team chat web application

Python 3.12+ ASGI counterpart of `GatewayChat.Api`. See `../../docs/python.md`
in the repository for install/run commands and security requirements.

The wheel bundles byte-for-byte copies of the canonical .NET dark frontend and
nonsecret default gateway configuration. Edit the canonical frontend and rebuild
this wheel to update it; do not maintain a second frontend copy.

This application does **not** implement platform authentication. Protected
deployments require App Service Easy Auth/group protection on every route.
The separately approved repository sandbox deliberately allows anonymous public
HTTPS/model usage at the user's accepted cost exposure; see `infra/python`.
Local CLI inference is disabled unless explicitly enabled on an unproxied
loopback-only host; never expose that mode publicly.
