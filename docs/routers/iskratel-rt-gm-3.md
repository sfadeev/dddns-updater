# Iskratel RT-GM-3 — WAN monitoring and recovery research

Research date: 2026-12-12. Status: in progress. Target: optional router monitoring and recovery module in DDDNS Updater. Observations below are from commands executed by the owner on the actual router, not from an emulator. Recovery has not yet been verified.

## 1. Tested environment

- Router: Iskratel RT-GM-3, Rostelecom GPON, firmware 1.6.1379 (owner-reported).
- Linux 3.18.21, MIPS, build dated 2024-05-31; BusyBox v1.00, msh shell.
- LAN address: 192.168.0.1; SSH port: 2222; username: `superadmin`.
- WAN: HSI PPPoE, interface `ppp0.1`, MTU 1450; VLAN 10/0 and NAT enabled (previously reported configuration).
- Observed WAN IPv4: `100.127.131.212`, peer `100.127.128.1` (CGNAT example, not a fixed address).
- Dropbear SSH server; shell process runs with root privileges as evidenced by the process listing. Avoid exposing legacy SSH on WAN.

## 2. Verified SSH access

Modern OpenSSH initially rejected key exchange and then host key negotiation. Server offered `diffie-hellman-group1-sha1,diffie-hellman-group14-sha1` and `ssh-rsa,ssh-dss`. The following combination worked, including noninteractive remote command execution (password authentication):

```sh
ssh -p 2222 \
  -o KexAlgorithms=+diffie-hellman-group14-sha1 \
  -o HostKeyAlgorithms=+ssh-rsa \
  superadmin@192.168.0.1 \
  'ip -4 addr show dev ppp0.1'
```

Scope legacy algorithms to this device; verify/pin its host key. Do not disable host key validation. SSH.NET compatibility has not been tested.

## 3. Verified read-only commands

```sh
ip -4 addr show dev ppp0.1
ip route
ps
pidof pppd
cat /var/run/ppp0.1.pid
cat /var/run/ppp-1.pid
cat /var/run/ppp-1.status
```

Example output of WAN query:

```text
35: ppp0.1: <POINTOPOINT,MULTICAST,NOARP,UP,LOWER_UP> mtu 1450 qdisc pfifo_fast state UNKNOWN group default qlen 3
    inet 100.127.131.212 peer 100.127.128.1/32 scope global ppp0.1
       valid_lft forever preferred_lft forever
```

Parse the local address after `inet`, not the peer address. `scope global` does not imply public Internet reachability; `state UNKNOWN` is normal in this observed connected PPP interface. Default route was through `ppp0.1`. PID files returned `3182` and `pid=3182` / `inf=ppp0.1`, respectively; status returned `connected`. PID and interface index are dynamic. Status file semantics across disconnection remain untested.

CGNAT range: 100.64.0.0/10. External IP discovery can report a public carrier NAT address even when the router has CGNAT. Use the actual WAN address for the configured router, not consensus voting against external IP providers.

## 4. PPP daemon investigation

Observed process: `pppd noescape file /etc/ppp/options.1`, PID 3182, PPid 1, UID 0. Relevant options (filtered to avoid credentials):

```text
lcp-echo-failure 3
lcp-echo-interval 30
lcp-echo-failure-2 0
lcp-echo-interval-2 0
lcp-timeout-1 10
lcp-timeout-2 10
linkname 1
persist
maxfail 0
holdoff 30
```

`/etc/ppp/options` does not exist. `/etc/ppp/options.1` may contain credentials; do not dump it unfiltered.

Attempted `kill -HUP 3182` while connected. Subsequent observations showed same address, PID and interface index, including later checks. No actual disconnect/reconnect was established. Do not treat this command as a verified recovery mechanism. `/proc/3182/status` showed SIGHUP caught, not blocked or ignored (`SigCgt ...eeff`, `SigBlk` zero, `SigIgn ...1000`). No proof of the handler's behavior. TERM/KILL were not attempted.

## 5. Other tools and negative findings

- `/usr/sbin/cli --help` and `cli wan` print usage but complain `rgdb: not found`. `cli wan info interface` and `cli wan info service` both failed with missing `rgdb`. No reconnect operation listed. Do not use modifying or deleting service commands.
- `/usr/sbin/wanka --help` returned `could not open config.` Purpose not verified.
- `/sbin/reboot` exists; reboot via SSH has not yet been tested (owner has used web reboot).
- `logread`, `busybox logread`, `tail` unavailable. Logs exist at `/var/log/messages` and `/var/log/all_messages`. Filtering the latter for `ppp|padi|pado|padt|lcp|hangup` produced no output; not proof that no reconnect took place.
- `/etc/init.d` contains `rcS` only. `/userfs/bin/cfg_manager`, `tcapi`, `tcci`, `ponmgr` exist. TrendChip/MediaTek/Econet heritage is an inference from names, not verified platform identification.

## 6. tcapi investigation (in progress)

`/userfs/bin/tcapi` prints commands: `set`, `unset`, `get`, `show`, `commit`, `save`, `read`, `readAll`, `staticGet`. No writes attempted.

All of these returned `no node information`:

```sh
/userfs/bin/tcapi get Wan_PVC0_Entry0 Active
/userfs/bin/tcapi get Wan_PVC0_Entry0 ISP
/userfs/bin/tcapi get Wan_PVC0_Entry0 IFName
/userfs/bin/tcapi get Wan_PVC0_Entry0 ServiceList
```

However, `/userfs/bin/tcapi show Wan | grep -iE 'Active|IFName|ServiceList|ISP|VLAN'` returned eleven pairs of `Active` and `ISP`: two `Active=Yes`, nine `Active=No`, all `ISP=3`. Node names were not retained by this filter. The meanings of `ISP=3` and the mapping to `ppp0.1` are not verified. Do not assume a node naming convention from another firmware.

Read-only probe (executed successfully):

```sh
/userfs/bin/tcapi show Wan | awk '/^[[:space:]]*[^=]+$/ {print; next} /^[[:space:]]*(Active|ISP|IFName|ServiceList|VLANID|VLANMode|Name|ConnectionType|WanMode)=/ {print}'
```

Observed `Node:Common`, `Node:PVC0` through `Node:PVC10`. PVC0 and PVC10 have `Active=Yes`; PVC1 through PVC9 have `Active=No`; all have `ISP=3`. No interface or service names were returned by the filter. Mapping to HSI and full tcapi node paths remain unverified. Next probe: query `Wan_PVC0` and `Wan_PVC10` for `Active`, then list attribute names only using `tcapi show` and `awk -F= 'NF>1 {print $1}'`. `commit` may change live connection state; do not invoke until the correct node and behavior are understood.

Follow-up: `tcapi get Wan_PVC0 Active` and `tcapi get Wan_PVC10 Active` both returned `Yes`, confirming these full node paths. The attribute-name-only probe `tcapi show Wan | awk -F= '/^Node:/ {print; next} NF>1 {print $1}'` returned the following schema:

- Common: TransMode, UniqueMac, sharepvc, CDVT_Enable.
- PVC0–PVC7: Active, PVCScanReserved, VPI, VCI, QOS, PCR, SCR, MBS, CDVT, ISP, ENCAP, IPVERSION, PPPv6Mode, PPPv6PD, MLDproxy, IPv6Extension, TPID.
- PVC8–PVC10: Active, ISP, IPVERSION, PPPv6Mode, PPPv6PD, MLDproxy, IPv6Extension.

No interface name, VLAN ID or PPPoE credentials appeared in this attribute list. These nodes may describe transport configuration rather than individual PPP sessions; this is an inference. Mapping to HSI remains unknown. Do not toggle Active or commit either node. Next read-only probes: `tcapi show WanInfo`, `tcapi show Wan_PVC0`, `tcapi show Wan_PVC10`, and directory listings of `/etc`, `/var/tmp`, `/var/run`. Review output for secrets before sharing. No configuration writes performed.


### Follow-up: web status and vendor control discovery

The web status page showed router uptime 47:34, PPP connection age 45:38, interface uptime 46:16, WAN connection counter 1 and unchanged CGNAT address. Together with unchanged interface index and PID, this is strong evidence that the earlier SIGHUP did not cause an observable reconnect. Do not use SIGHUP as a validated recovery action.

- `tcapi show WanInfo`: `no node information`.
- `tcapi show Wan_PVC10`: Active=Yes, ISP=3, IPVERSION=IPv4/IPv6, PPPv6Mode=1, PPPv6PD=Yes, MLDproxy=No, IPv6Extension=0. No confirmed HSI mapping. No result for `show Wan_PVC0` was supplied in this round.
- Directory listings revealed `/etc/scripts`, `/etc/config`, `/etc/stat.xml`, `/var/tmp/tcapi_sock`, and `/var/tmp/PPPD_<pid>.msq`. The `csmd` process and `/usr/sbin/csmctl` utility may participate in proprietary service control; their semantics are unknown.
- The next read-only probes are directory listings of `/etc/scripts`, `/etc/config`, and `/www`; inspect targeted script or web interface files only after identifying them. Avoid dumping full configuration or credentials. A sanitized HAR capturing a supported WAN action or reboot remains an alternative.
- No new configuration changes were performed. Reconnect and SSH reboot remain unvalidated.

### Follow-up: firmware scripts and web resources

Directory listings confirmed `/etc/scripts/system.sh`, `/etc/scripts/pre_reboot.sh`, `/etc/scripts/system_persist.sh`, and `/etc/scripts/misc`. Web resources include `/www/setup`, `/www/status`, `/www/maintenance`, and `/www/js`. The configuration directory contains `datamodel_stat.xml` and encrypted model/default configuration resources; no decryption or configuration modification is needed for this investigation.

Next read-only probes: inspect `pre_reboot.sh` and `system.sh` using `cat` (do not execute them), and list `/www/setup`, `/www/maintenance`, `/www/status`, and `/etc/scripts/misc`. Look for supported WAN reconnect and clean reboot paths. No recovery operation was tested in this round.

## 7. Proposed DDDNS Updater integration (not implemented)

1. Optional router driver; preserve current DNS-only behavior by default.
2. Obtain WAN address and classify CGNAT using existing validation. Do not publish carrier NAT address if configured WAN is nonpublic or unavailable.
3. Keep monitoring and recovery independently configurable. Support multiple router models, initially Iskratel and Keenetic.
4. Recovery must be explicitly enabled, bounded by retries/cooldown and serialized per router. Prefer verified PPP reconnect to reboot; no unconditional fallback from an unknown monitoring state.
5. Coordinate DNS update after recovery and confirmed public WAN IP. No separate daemon required.
6. Unit-test parsing and recovery policy; integration tests on hardware with local access and a recovery path. No automated recovery command is currently validated.

### Follow-up: service scripts and targeted web templates

`system.sh` uses `/usr/sbin/csmctl fad <service> start|stop` for numerous services, including SSH, routing, DHCP and cfgmanager, but does not explicitly manage pppd. Its restart action stops and starts the entire listed service set. `pre_reboot.sh stop|restore` delegates to system.sh; it is not itself a reboot command. `system_persist.sh` starts systime, sehd, appmgrd, layer2Bridging and firewall. Do not execute these broad service scripts for WAN recovery.

Directory listings identify `/etc/scripts/misc/nreboot.sh`, `/etc/scripts/misc/haltdemand.sh`, `/www/status/st_waninfo_tl.htm`, `/www/status/get_wanConnStatus_tl.htm`, `/www/setup/sp_internet_tl.htm`, and `/www/maintenance/mt_system_tl.htm`. Their contents and semantics remain unverified. Next read-only probes: cat nreboot.sh and haltdemand.sh; inspect the WAN and system templates for reconnect/disconnect/reboot handlers. No recovery action tested in this round.

### Follow-up: vendor reboot wrapper and web data model

`/etc/scripts/misc/nreboot.sh` was read and contains exactly:

```sh
#!/bin/sh
[ "$1" != "" ] && sleep "$1"
reboot
```

This confirms the existence of a vendor-supplied delayed reboot wrapper, not successful execution or its use by the web UI. `haltdemand.sh` conditionally invokes `startburning.sh`; it is unrelated to validated WAN recovery and must not be executed for this purpose.

The WAN status template references `WAN_PON/WANConnectionDevice#/WANPPPConnection#/` and analogous transport trees, including ConnectionStatus and ConnectionTrigger. No reconnect handler was found by the supplied grep. The internet settings template references `/runtime/pppoe/Enable`, Username, Password and FirstSet, and includes `/js/setup/sp_internet_tl.js`. Do not dump rendered templates containing credentials. The system maintenance template invokes `do_save_reboot()`; backend linkage to nreboot.sh is not established.

Decision: stop speculative configuration probes for the initial implementation. Candidate recovery test: run `/etc/scripts/misc/nreboot.sh 5` over LAN SSH only when local recovery access is available. Expect SSH disconnection; subsequently verify uptime reset, WAN reconnection, and address classification. A new public address is not guaranteed. Until tested, reboot remains an unvalidated action. No configuration writes or reboot performed in this round.

### Final hardware test: reboot recovery (2026-12-12)

The delayed vendor reboot wrapper was tested interactively over LAN SSH (`/etc/scripts/misc/nreboot.sh 5`). The SSH connection closed remotely. The subsequent web status screenshot confirms a successful router restart and restored PPPoE: device uptime 124 s, WAN interface uptime 44 s, connection uptime 4 s, WAN link connection count 1. The previous CGNAT address was replaced by a public-range IPv4 address (actual public address omitted from this public-project document). This is one successful recovery experiment, not a guarantee of public address assignment or inbound reachability. The precise elapsed time from command invocation to restored service was not measured; device uptime suggests roughly 120 s after boot to the reported connected state.

**Validated initial recovery operation:** `/etc/scripts/misc/nreboot.sh 5`. This supersedes earlier statements that no recovery operation had been validated. A PPPoE-only reconnect remains unverified. Suggested initial recovery grace period: at least 180 s, configurable, with polling and bounded retry/cooldown; this is a design proposal, not a measured maximum. SSH disconnect alone is not proof of reboot; verify uptime reset and WAN status before considering recovery successful. Validate the public-range WAN address and, where appropriate, compare with the external IPv4 via the same uplink before updating DNS. Never initiate a reboot merely because SSH or monitoring fails.

### Final SSH verification (2026-12-12, 22:46:01 router local time)

A second noninteractive SSH session successfully executed `uptime; ip -4 addr show dev ppp0.1; cat /var/run/ppp-1.status` after reboot. The router reported uptime of 3 minutes, interface `ppp0.1` UP/LOWER_UP with MTU 1450, the same newly assigned public-range IPv4 as in the post-reboot web screenshot, and PPP status `connected`. This confirms that LAN SSH access and the WAN monitoring commands survived reboot, and that the configured MTU persisted. The actual public address is intentionally omitted. Noninteractive invocation of the reboot wrapper itself and external inbound reachability have not yet been tested. The observed recovery is a single successful trial.
