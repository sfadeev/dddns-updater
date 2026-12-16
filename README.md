# dddns updater

Yet another dynamic DNS updater focused on Russian DNS providers.

Inspired by [qdm12/ddns-updater](https://github.com/qdm12/ddns-updater) 

[![Build status](https://github.com/sfadeev/dddns-updater/actions/workflows/docker-publish.yml/badge.svg)](https://github.com/sfadeev/dddns-updater/actions/workflows/docker-publish.yml)
[![Last release](https://img.shields.io/github/v/release/sfadeev/dddns-updater?label=Last%20release)](https://github.com/sfadeev/dddns-updater/releases)

## Features

1. Allow using your domains without having [Static IP](https://en.wikipedia.org/wiki/IP_address#Static_IP)
2. Available as a Docker image at [ghcr.io](https://github.com/sfadeev/dddns-updater/pkgs/container/dddns-updater)
3. Update `A` record of configured domains in `.json` file for supported DNS providers
4. Store IP updates history in `.json` file
5. Simple web UI to view updates history
6. Backup configuration and updates history files
7. **Optional** Send notifications with [Apprise](https://github.com/caronc/apprise)
8. **Optional** Healthcheck with [Healthchecks.io](https://healthchecks.io/)
9. **Optional** Integration with logging systems e.g. [Seq](https://datalust.co/seq)
10. **Optional** Router watchdog for WAN monitoring and CGNAT recovery (Iskratel RT-GM-3, Keenetic)

## Setup

### Container

1. Create a directory for program, e.g. `dddns-updater`
2. In program directory create a directory `data` for settings and updates history files
3. Write a JSON configuration file in `data/settings.json`, for example:
```json
{
  "Settings": {
  	"BaseUrl": "http://192.168.1.1:8080/"
  },
  "Providers": [
    {
      "Provider": "provider",
      "Domains": [
        "my-domain.ru"
      ],
      "Username": "provider-user",
      "Password": "provider-password"
    }
  ]
}
```
4. In program directory write in file `docker-compose.yml`, for example:
```yaml
services:
    dddns-updater:
        container_name: dddns-updater
        image: ghcr.io/sfadeev/dddns-updater:latest
        ports:
            - 8080:8080
        restart: unless-stopped
        volumes:
            - ./data:/app/data
```
5. Run container with command:
```sh
  docker compose up -d
```

ASP.NET Core Data Protection keys are persisted in `data/data-protection-keys` to preserve antiforgery tokens across container redeployments.

## Configuration

Main configuration of service is stored in `appsettings.json` supplied in docker image.

Configuration precedence, from lowest to highest:

1. Built-in defaults.
2. `appsettings.json`.
3. `appsettings.{Environment}.json`.
4. `data/settings.json`.
5. Environment variables.
6. Command-line arguments.

Later sources override earlier ones by key. Existing `data/settings.json` files
continue to override the bundled defaults.

Web UI authentication and authorization are intentionally outside the scope of
this service. The operator is responsible for restricting access through network
isolation, firewall rules, an authenticated reverse proxy or other external
mechanisms.

Start with the following sample content in `data/settings.json`:

```json
{
  "Settings": {
  	"BaseUrl": "http://192.168.1.1:8080/"
  },
  "Providers": [
    {
      "Provider": "provider-1",
      "Domains": [
        "domain-1.ru"
      ],
      "Username": "user-1",
      "Password": "password-1"
    },
    {
      "Provider": "provider-2",
      "Domains": [
        "domain-2.ru"
      ],
      "Username": "user-2",
      "Password": "password-2"
    }
  ]
}
```

### Settings

Common options in section `Settings`

| Option                 | Default               | Description                                           |
|------------------------|-----------------------|-------------------------------------------------------|
| `BaseUrl`              |                       | Base URL for web UI                                   |
| `UpdatesFilePath`      | `./data/updates.json` | File to store updates history                         |
| `BackupDirPath`        | `./data/`             | Directory for backups                                 |
| `BackupFileNamePrefix` | `backup`              | Backup filename prefix                                |
| `MaxUpdatesPerDomain`  | `10`                  | Max records in updates history stored for each domain |
| `MaxBackups`           | `7`                   | Max backup files count                                |
| `CheckInterval`        | `00:05:00`            | Regular DNS polling interval. Must be positive.       |
| `MaxBackoff`           | `02:00:00`            | Maximum local failure backoff interval. Must be greater than or equal to `CheckInterval`. |
| `BackoffMultiplier`    | `2`                   | Exponential backoff multiplier. Must be finite and greater than `1`. |
| `BackupInterval`       | `00:30:00`            | Fixed interval between backup checks. Must be positive. |

Scheduling defaults are built into the application and should not be duplicated in
`appsettings.json`. Quartz cron scheduling has been removed: legacy
`Quartz:UpdateDns` and `Quartz:BackupConfig` settings are ignored. Replace them
with `CheckInterval` and `BackupInterval` in `Settings`. DNS polling and the
initial backup check run immediately at startup; DNS failures back off
exponentially per provider, WAN IP changes reset DNS backoff, and provider
`Retry-After` headers remain authoritative. Failed backups retry at the next
fixed backup interval.


### Router Watchdog

Optional. Monitors the router WAN IPv4 address and, when enabled, uses it as the
only IP source for DNS updates. Automatic reconnection is separately disabled by
default.

```json
{
  "RouterWatchdog": {
    "Enabled": true,
    "ReconnectEnabled": false,
    "Router": {
      "Type": "IskratelRtGm3",
      "Host": "192.168.0.1",
      "Username": "superadmin",
      "Password": "router-password"
    }
  }
}
```

Policy values and provider-specific connection defaults can be omitted. The
required authentication values depend on the router type: Iskratel uses
`Username` and `Password`, Keenetic uses `ApiToken`. With
`Enabled: false`, external IP discovery and regular DNS polling are
unchanged. With `Enabled: true`, external IP
providers are not queried, and DNS updates are suspended while the WAN IPv4
address is nonpublic, unavailable, stale or a reconnection is in progress. A
confirmed public address resumes updates and requests an immediate DNS update.
`ReconnectEnabled: false` keeps monitoring-only mode.

Keenetic example (RCI over HTTPS with an access token):

```json
{
  "RouterWatchdog": {
    "Enabled": true,
    "ReconnectEnabled": false,
    "Router": {
      "Type": "Keenetic",
      "Host": "192.168.1.1",
      "ApiToken": "router-token",
      "TlsServerName": "router.example.net"
    }
  }
}
```

Example values are placeholders. `TlsServerName` is the certificate hostname of
the router, while `Host` remains its LAN address. Requests connect directly to
`Host`, so router management does not depend on DNS or WAN connectivity, but the
router certificate must be valid for `TlsServerName` and normal TLS validation
stays enabled.

#### Watchdog settings

| Option | Default | Description |
| --- | --- | --- |
| `Enabled` | `false` | Enables router monitoring and router-based IP discovery. |
| `ReconnectEnabled` | `false` | Allows automatic WAN reconnection for a nonpublic IPv4 address. Requires `Enabled`. |
| `CheckIntervalSeconds` | `60` | Interval between regular WAN status checks. Must be positive. |
| `ReconnectTimeoutSeconds` | provider default (Iskratel: `300`, Keenetic: `180`) | Maximum recovery time after initiating reconnection. |
| `MaxReconnectAttempts` | `5` | Unsuccessful attempts allowed in one sequence before cooldown. |
| `ReconnectCooldownSeconds` | `3600` | Cooldown after the attempt limit is reached. Monitoring continues during cooldown. |

A completed reconnection that still yields a nonpublic address counts as
unsuccessful. Attempt limits and cooldown survive application restarts.

#### Router settings

| Option | Required | Default | Description |
| --- | --- | --- | --- |
| `Type` | when enabled | | Router provider identifier: `IskratelRtGm3` or `Keenetic`. |
| `Host` | when enabled | | Router hostname or IP address. |
| `Port` | | `22` (Iskratel), `443` (Keenetic) | Management connection port. |
| `Username` | Iskratel | | SSH username. |
| `Password` | Iskratel | | SSH password. Never logged or included in notifications. |
| `ApiToken` | Keenetic | | RCI access token. Never logged or included in notifications. |
| `TlsServerName` | | `Host` | Keenetic certificate hostname used for TLS SNI and validation while connecting directly to `Host`. |
| `WanInterface` | | `ppp0.1` (Iskratel), `PPPoE0` (Keenetic) | WAN interface to monitor. |
| `HostKeyFingerprint` | | | Iskratel only. Optional SSH SHA256 fingerprint, for example `SHA256:ohD8VZEXGWo6Ez8GSEJQ9WpafgLFsOfLOtGGQCQo6Og`. |

For the Iskratel RT-GM-3, automatic reconnection reboots the router and
interrupts Internet access. For Keenetic, automatic reconnection disables and
re-enables only the configured WAN interface; it does not reboot the router or
save its configuration. Recovery is confirmed through fresh interface state and
a new WAN session, not by the command acknowledgement alone.

#### Environment variables

Use the standard .NET syntax with double underscores. Environment variables
override `data/settings.json`; command-line arguments override both:

```sh
RouterWatchdog__Enabled=true
RouterWatchdog__ReconnectEnabled=false
RouterWatchdog__Router__Password=router-password
RouterWatchdog__Router__ApiToken=router-token
```

Do not commit credentials to `data/settings.json` or any tracked file.

#### SSH host key trust (Iskratel only)

1. Configure `HostKeyFingerprint` for explicit trust (recommended), or let the
   first successful connection pin the SHA256 fingerprint in
   `data/router-watchdog.json` (trust on first use). A warning is logged.
2. Every later connection must present the same key. A changed key is rejected,
   a notification is sent, and the stored key is not replaced automatically.
3. Obtain the fingerprint with:
   ```sh
   ssh-keyscan -p 22 -t rsa 192.168.0.1 | ssh-keygen -lf -
   ```
4. After a legitimate router replacement or factory reset, stop the application
   and remove `known_host_key_fingerprint` from `data/router-watchdog.json`, or
   set the new `HostKeyFingerprint` explicitly.

The legacy SSH algorithms required by the Iskratel firmware are enabled only for
this router connection.

#### State file

`data/router-watchdog.json` is runtime state in the existing `./data` volume. It
stores `failed_reconnect_attempts`, `cooldown_until` and
`known_host_key_fingerprint`. It contains no router password or API token.
Deleting it resets both reboot protection and pinned SSH trust, so do that
deliberately. No additional volume is required.

### Providers

For each provider in section `Providers` specify domain(s) and other provider specific parameters

#### Beget

Example configuration

```json
{
  "Providers": [
    {
      "Provider": "beget",
      "Domains": [
        "my-domain.ru", "sub.my-domain.ru" 
      ],
      "Username": "beget-user",
      "Password": "beget-password"
    }
  ]
}
```

| Option   | Required           | Description                                   |
|----------|--------------------|-----------------------------------------------|
| `Username` | :white_check_mark: | Beget username                                |
| `Password` | :white_check_mark: | Beget password                                |
| `ttl`      |                    | TTL for `A` records in seconds (default `300`) |

The provider reads the current record set with `dns/getData` and sends supported records back to `dns/changeRecords`, because Beget replaces the stored record set on update. `DNS` and `DNS_IP` are intentionally excluded from the request: sending Beget's nameserver list back causes `Child ns hostname not valid`. If `getData` contains record types that cannot be safely written back (for example `CAA` or `SRV`), the update is refused instead of silently dropping them. Beget may normalise TTLs for root `A`, `MX` and `TXT` records and ignore the requested TTL (observed change: `300` to `600` seconds).

Links

1. Beget API documentation (en) - https://beget.com/en/kb/api/dns-administration-functions
2. Beget API documentation (ru) - https://beget.com/ru/kb/api/funkczii-upravleniya-dns (ru)

#### Timeweb

Example configuration

```json
{
  "Providers": [
    {
      "Provider": "timeweb",
      "Domains": [
        "my-domain.ru", "sub.my-domain.ru" 
      ],
      "Username": "timeweb-user",
      "Password": "timeweb-password",
      "appkey": "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX"
    }
  ]
}
```

| Option   | Required           | Description                                               |
|----------|--------------------|-----------------------------------------------------------|
| `Username` | :white_check_mark: | Timeweb username                                          |
| `Password` | :white_check_mark: | Timeweb password                                          |
| `appkey`   | :white_check_mark: | Timeweb API key, should be requested from Timeweb support |

Links

1. Timeweb API documentation (ru) - https://timeweb.com/ru/docs/publichnyj-api-timeweb/metody-api-dlya-virtualnogo-hostinga/#poluchenie-resursnyh-zapisej-domena


#### Reg.ru

> [!WARNING]
> Reg.ru DNS provider implementation not completed, because provider requires to specify static IPs to access API and does not allow access API from dynamic IP address.

Links

1. Reg.ru API documentation (ru) - https://www.reg.ru/reseller/api2doc


#### Rucenter

> [!WARNING]
> Rucenter DNS provider implementation not completed, because provider does not have free plans to access DNS API.

Links

1. Rucenter API documentation (ru) - https://www.nic.ru/help/api-1390/
2. Rucenter app registration - https://www.nic.ru/manager/oauth.cgi
3. Dynamic DNS API - https://www.nic.ru/help/dinamicheskij-dns-dlya-razrabotchikov_4391.html

### Notifications

Service notifies about events (successful DNS updates or errors during updates) using [Apprise](https://github.com/caronc/apprise)

Example configuration to notify to [Telegram bot](https://github.com/caronc/apprise/wiki/Notify_telegram):

```json
{
  "Apprise": {
    "ServiceUrl": "http://192.168.1.101:8008/notify/",
    "NotifyUrls": [
      "tgram://{bot_token}/{chat_id}/"
    ]
  }
}
```

| Option     | Description                                       |
|------------|---------------------------------------------------|
| `ServiceUrl` | URL of deployed Apprise service                   |
| `NotifyUrls` | Collection of notification URLs in Apprise format |

Apprise support 100+ services to notify, for full list see [Apprise Wiki](https://github.com/caronc/apprise/wiki)

### Healthcheck

Example configuration to send healthcheck pings with [Healthchecks.io](https://healthchecks.io/)

```json
{
  "HealthcheckIo": {
    "Url": "https://hc-ping.com/<uuid>"
  } 
}
```

| Option | Description                                                              |
|--------|--------------------------------------------------------------------------|
| `Url`    | Base URL of [Healthcheck.io API](https://healthchecks.io/docs/http_api/) |


### Logging

Service use [Serilog](https://serilog.net/) for logging.

Default logging configuration can be extended in `data/settings.json`, e.g. to integrate with logging services.

Example configuration to integrate with [Seq](https://datalust.co/seq):

```json
{
  "Serilog": {
    "Using":  [ "Serilog.Sinks.Console", "Serilog.Sinks.Seq" ],
    "WriteTo": [
      {
        "Name": "Console",
        "Args": {
          "outputTemplate": "[{Level:u5}] ({MachineName}/{ThreadId}) {SourceContext} - {Message:lj}{NewLine}{Exception}"
        }
      },
      {
        "Name": "Seq",
        "Args": {
          "serverUrl": "http://192.168.1.100:5341",
          "apiKey": "XXXXXXXXXXXXXXXXX",
          "controlLevelSwitch": "$controlSwitch"
        }
      }
    ]
  }
}
```

> [!NOTE]
> Console sink configuration required to write logs to docker.

| Option             | Description                                                                                                                                                        |
|--------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `serverUrl`          | URL of Seq service                                                                                                                                                 |
| `apiKey`             | API key generated in Seq for these service                                                                                                                         |
| `controlLevelSwitch` | Switch to control logging level. Default level specified in `appsettings.json` is `Information`, but it can be controlled from from Seq web UI using these switch. |
