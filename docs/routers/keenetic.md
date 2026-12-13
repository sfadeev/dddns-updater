# Keenetic router integration

## 1. Compatibility and verification scope

The RCI (REST Core Interface) API was tested on a Keenetic Giga III running KeeneticOS 5.2.1 (Dev channel). The tested WAN connection type was PPPoE. Compatibility with other devices, firmware versions and WAN connection types has not been established.

## 2. Transport and authentication

Use HTTPS and the `X-NDMA-TKN` request header containing an access token generated in the router's management interface. No interactive browser session is required.

Connect directly to the configured router LAN address while using its certificate hostname in the HTTPS URL and TLS SNI. This avoids dependence on external DNS resolution and WAN connectivity for routing requests to the router. Normal certificate chain, hostname and validity checks must remain enabled. Certificate expiration and trust failures must be treated as communication failures.

Observed behavior:

1. Token authentication over HTTP returns HTTP 403 with `X-Detail: 0x2310, secure connection required`.
2. HTTPS addressed by IP alone may fail during TLS negotiation.
3. HTTPS using the certificate hostname and a direct LAN connection succeeded with normal certificate validation.
4. A request without credentials returned HTTP 401; token-authenticated read requests succeeded.

Illustrative diagnostic request (replace placeholders locally):

```sh
curl --noproxy '*' \
  --resolve 'router.example.invalid:443:192.0.2.1' \
  -H "X-NDMA-TKN: $TOKEN" \
  'https://router.example.invalid/rci/show/version'
```

All addresses, hostnames, token values and numeric sample data in this document are synthetic or generic placeholders. The reserved example address and hostname are not operational endpoints. Never log the token, authentication headers or complete router responses.

## 3. Read operations

| Method | Path | Purpose |
| --- | --- | --- |
| GET | `/rci/show/version` | Device and firmware identification |
| GET | `/rci/show/system` | Router uptime |
| GET | `/rci/show/interface?name=PPPoE0` | Selected WAN interface status |

Use a configurable interface name, URL-encoded as a query parameter. A named interface request returns a single JSON object, not a dictionary of all interfaces. Fetching all interfaces is unnecessary and may expose unrelated configuration.

### 3.1. WAN status

Synthetic minimal example based on observed response structure:

```json
{
  "id": "PPPoE0",
  "type": "PPPoE",
  "link": "up",
  "connected": "yes",
  "state": "up",
  "address": "192.0.2.10",
  "global": true,
  "uptime": 3600,
  "session-id": 1234,
  "last-change": "3600.123456"
}
```

1. `address` is the interface IPv4 address. Use the existing application IPv4 classification; `global: true` does not establish public routability. The documentation-only address above is not a public-IP test fixture.
2. `connected`, `link` and `state` are strings. The connected state shown above was observed. Disconnected and transitional response shapes have not been captured.
3. `uptime` is a numeric interface uptime in seconds; it is distinct from router uptime.
4. `session-id` is numeric on the tested PPPoE interface. `last-change` is a string. Their usefulness as session-change indicators should be tested; do not assume session IDs always change.
5. Missing or malformed mandatory fields and contradictory states must not be interpreted as a confirmed public WAN connection or as grounds for automatic reconnection.

### 3.2. Router uptime

`GET /rci/show/system` returns a JSON object containing uptime as a string:

```json
{"uptime":"7200"}
```

The value represents seconds. Treat unavailable router uptime as optional diagnostic information, not a substitute for valid WAN state.

## 4. WAN reconnection

The stock web interface's PPPoE reconnect action sends a batch to `POST /rci/`. It disables and enables the selected interface and then saves configuration. A separate hardware experiment confirmed that the first two commands alone work over token-authenticated HTTPS and establish a new PPPoE connection. Saving the configuration is therefore unnecessary for this operation.

Request content type: `application/json`.

```json
[
  {"interface":{"up":false,"name":"PPPoE0"}},
  {"interface":{"up":true,"name":"PPPoE0"}}
]
```

Observed successful response structure (generic interface identifier):

```json
[
  {
    "interface": {
      "up": {
        "status": [
          {
            "status": "message",
            "code": "72155286",
            "ident": "Network::Interface::Base",
            "message": "\"PPPoE0\": interface is down."
          }
        ]
      }
    }
  },
  {
    "interface": {
      "up": {
        "status": [
          {
            "status": "message",
            "code": "72155286",
            "ident": "Network::Interface::Base",
            "message": "\"PPPoE0\": interface is up."
          }
        ]
      }
    }
  }
]
```

1. Check both command results, not just HTTP success. The same code appears for both operations; it does not distinguish their direction.
2. A batch is not known to be transactional. If disabling succeeded but enabling failed, or the execution outcome is ambiguous, inspect the interface and attempt a bounded enable-only recovery when necessary. Do not blindly retry the full batch. Report unresolved partial execution explicitly.
3. Do not issue `system configuration save`, reboot the device, or modify unrelated interfaces or settings.
4. Command acknowledgement alone is not WAN recovery. Poll fresh interface status and confirm a new connection before accepting the resulting IPv4. A changed IP is not required: disconnection followed by reconnection, reduced interface uptime or changed session ID can provide evidence of a new session.
5. Apply existing Watchdog recovery deadlines, cancellation, attempt limits and cooldown. Never treat communication or authentication failures as evidence of a non-public WAN address.

## 5. Hardware observations and remaining checks

1. Named WAN status reads and token authentication were verified.
2. Both the web UI reconnect action and the token-authenticated two-command batch successfully established a new PPPoE connection and received a different public IPv4 address.
3. The web UI displayed a reset connection uptime after both experiments. Router uptime continuity and the change in session ID were not independently measured after the final experiment.
4. Actual WAN recovery duration, disconnected response shape, partial batch failure, same-IP reconnection and certificate validation during WAN outage still require validation. Cover failure cases using synthetic tests rather than deliberately damaging live connectivity.
5. Local access was demonstrated using an explicit address mapping. Operation during a complete WAN outage has not yet been independently tested.

## 6. References

1. [Keenetic access tokens](https://support.keenetic.com/explorer/kn-1621/en/145107-access-tokens.html)
2. [Keenetic command-line interface](https://support.keenetic.com/hero/kn-1012/en/18480-command-line-interface--cli-.html)
3. [Community RCI API reference](https://github.com/Eralde/rci-tools/blob/master/docs/RCI_API.md)

The exact request and successful response shapes above are based on hardware observations, not a claim that every RCI implementation behaves identically.
