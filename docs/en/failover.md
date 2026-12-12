[← Documentation](../README.md) · **English** · [Русский](../ru/failover.md)

# Failover and probes

## Switching which node clients use

Every client config names one host and pins the fleet's server public key. Failover is therefore
nothing more than making that host resolve to a different node: same key, same subnet, same
obfuscation profile, different server. Nothing is reissued, no node re-applies anything, and the
fleet revision deliberately does not move.

What a switch does change is which addresses are on offer. A peer sent through one of a node's
[egress addresses](panel.md#nodes) asked for it by name, so on the new node it leaves through the
address called by that name - and where the new node has none, through that node's default. The
peer keeps working either way; its row in the peer list says when the name is doing nothing today.

In the panel: **Nodes → Make active** on the node you want clients on. Each node shows the public
address its own agent discovered, which is what the record is pointed at, and the card at the top
of the page shows the record, its TTL, and whether the panel's own resolver already agrees.

With `AWG_CLOUDFLARE_API_TOKEN` and `AWG_CLOUDFLARE_ZONE_ID` set, the panel edits the record
itself - an A or AAAA record, never proxied, since the orange cloud carries HTTP only and would
swallow the tunnel. The token needs `Zone:Read` and `Zone:DNS:Edit` on that zone and nothing
else. If the API refuses, the switch is refused with it: the panel never claims a node is active
while the record still points elsewhere.

Before every edit the panel checks that the record name actually belongs to the configured zone,
and that it answers through exactly one address record. A name with several A records, both an A
and an AAAA record, or a CNAME is refused with a reason rather than having "the first" record
moved while clients keep resolving the others. A name with no address record at all is not an
error: the panel creates it.

Without a token the button still works - it records which node is active and shows the record to
set - and the resolver check is what confirms you made the change.

A client moves over when its tunnel next resolves that name, which is not the same thing as when
the record changes. WireGuard resolves the endpoint once, as the tunnel comes up, and then holds
the address it was given - so the TTL is the speed limit for a client that reconnects, and a client
that never reconnects stays where it is for as long as the old node keeps answering. Switching away
from a node that is **down** needs nothing else: there is nothing left to hold anybody there, and
a client whose handshakes go unanswered reconnects on its own (the desktop and mobile apps resolve
the name again when they do; `awg-quick` on a server holds its address until the tunnel is
restarted).

If a node reports no address at all, its agent could not reach any echo service. Set `AWG_PUBLIC_IP`
on that node to state it directly.

## Draining a node

Switching the record decides where the *next* connection goes. It moves nobody who is already
connected - which is why the panel tells you who that is, on the node's own card:

```
3 connected here · 2 pointed here, silent
```

**Connected here** is a peer that handshaked through this node inside the last three minutes.
Powering the node off drops those sessions, and they come back on whatever the record answers
within a handshake retry. **Pointed here, silent** is a peer whose last handshake anywhere in the
fleet was through this node and which is saying nothing now: a phone in a pocket, a laptop asleep.
Those are the ones a shutdown breaks quietly - they will wake up pointed at a server that is gone
and stay broken until their client resolves the name again. *Peers on this node* in the node's menu
lists both groups by name.

So the procedure is: repoint the record, watch **Clients connect here** move to the new node, then
watch the old node's count fall as devices reconnect for their own reasons - a network change, a
sleep and wake, an app restart. Power it off when what is left is small enough to accept. The
count is what that decision costs, not a progress bar: it will not reach zero on its own while the
node is still answering.

Three limits are worth knowing, because the number is evidence rather than a fact:

- A handshake is all there is. A peer that sends nothing and has no persistent keepalive produces
  none at all, so the silent number is a ceiling on who would notice and not a count of them.
- The whole answer is as old as that node's last status report. A node nothing has been heard from
  reads zero connected because nothing vouches for anybody - not because it is empty, and the line
  says so.
- A peer is credited to one node, the one that saw its newest handshake, so the numbers across the
  fleet add up to the people who are connected. Two devices sharing one config on two nodes
  therefore read as one.

A revoked node is the sharpest case. Revoking stops configuration reaching it, not traffic leaving
through it, which is what the warning after a [rotation](panel.md#settings) is about - and its card
still carries the count, so that warning has a number behind it.

## Automatic failover and probes

A blocked node looks perfectly healthy from the inside: its agent reports in, the interface is up,
and clients simply cannot reach it. So the panel judges each node from two kinds of evidence:

- **the agent's own reports** say whether the node runs - tunnel up, reporting on time;
- **probes** say whether a client can reach it. A probe is the node image run with
  `AWG_ROLE=probe` on a host where your clients are - ideally inside the network that does the
  blocking. Every minute it brings up a throwaway interface against each node, with a real client
  key and the fleet's wire format, waits for the AmneziaWG handshake, and then fetches a page
  through the tunnel. Only an answer counts: the common block lets the first handshake through and
  drops everything after it, so a handshake alone would read a blocked node as healthy. A TCP
  connect or a ping would sail through exactly the blocks that matter.

Together they give each node one of these states, shown on its card:

| State | Meaning |
| --- | --- |
| healthy | A probe got traffic through the tunnel - or, with no probe watching, the agent reports the tunnel up. A completed handshake on its own is not enough, for the reason above. |
| blocked | The agent reports the tunnel up, and no probe gets traffic through. The reason says whether the handshake itself failed (address or port blocked) or completed with nothing after it (DPI, or the node's egress is broken). |
| down | The agent reports the tunnel down, or neither the agent nor any probe reaches it. |
| silent | No status report for `AWG_NODE_STALE_SECONDS` and no probe watching it. |
| unknown | Enrolled, and has not reported yet. The panel has not been told anything, which is not the same as a node being unwell. |
| revoked | Cut off on purpose: it receives no further configuration, so the panel records nothing about it and failover will not pick it. |

Add a probe under **Nodes → Probes → Add probe**; the panel hands you a `docker run` line. A probe
never receives a bundle and never holds the fleet private key: it is a client of the fleet with a
key of its own, hidden from the client list, and a probe token cannot enroll a node or the other
way round. If the probe cannot even run its check, that is reported as a probe error and never
counts against the node, so a broken probe can never move traffic.

If you prefer compose, use `.env.probe.example` with `compose.probe.yaml`.

**Automatic failover** is off until you arm it under **Nodes → Automatic failover**, and it can
only be armed with a DNS provider configured - arming it runs the same zone and record checks as a
switch, so a problem shows up while you are looking. Once armed, the panel moves the record when
the active node has been blocked, down or silent for `AWG_FAILOVER_GRACE_SECONDS`. It picks a node
that is healthy right now, has an address, runs the current bundle schema and is not excluded -
preferring one that has applied the latest revision, then one probes have reached, then the lowest
priority number (set per node under **Failover settings**), and finally the one enrolled first, so
that two otherwise equal nodes are not picked between at random. A node still below the fleet's
identity revision is refused outright rather than merely ranked low: it answers with the previous
key pair, so no config issued since the rotation can handshake with it. It then waits
`AWG_FAILOVER_COOLDOWN_MINUTES` after any switch, including **Make active**. Both ways of moving
the record use the same DNS service and leave the fleet revision unchanged.

**Automatic failback** is a separate switch on the same card and is off by default. With automatic
failover armed, it can move the record from a healthy active node to one with a strictly lower
priority number. The preferred node must allow automatic switching, have an address, be fully
in sync and pass five minutes of health checks with fresh evidence during that window. With any
non-revoked probe enrolled, a fresh successful traffic check through the tunnel is required.
Handshake-only checks do not qualify. With no probes enrolled or all probes revoked, fresh agent
reports suffice. The cooldown also applies after a manual
switch. Turning automatic failover off pauses failback and keeps its setting.

DNS changes affect the next connection. Existing tunnels stay on the node they already use,
and clients keep their existing configurations.

With failover left manual the panel still watches: it tells you when a node is blocked or down, and
when a switch is due, and leaves the button to you.

Notifications go to a webhook (`AWG_NOTIFY_WEBHOOK_URL`, a JSON POST) and/or Telegram
(`AWG_NOTIFY_TELEGRAM_BOT_TOKEN` and `AWG_NOTIFY_TELEGRAM_CHAT_ID`): nodes becoming blocked, down,
silent or recovering, switches (including failback), and a failover that is stuck or refused.
**Test** sends one.

If Control cannot reach Telegram, run [awg-notifier on another host](notifier.md).

### Probe connectivity

The **Probes** card shows when the panel last received a report. A newly enrolled probe is
`pending` until its first report. Any accepted report makes it `online`, even when every check
failed. A probe with no targets sends an empty report. Upgrade the probe image to get this
heartbeat on idle installations.

After more than `AWG_PROBE_STALE_SECONDS` (default 300) without a report, measured from
enrollment if necessary, the probe is `offline`. On the next monitor pass the active panel logs
`probe.offline` and sends it through configured notification channels, including Telegram and
webhook. The first pass that sees fresh reports sends `probe.recovered`. This works in manual
mode too. A continuing outage is announced once per active panel run, including at startup.
Revoked probes are excluded. Probe silence alone does not trigger a DNS switch.

If a failed check expires and the agent still reports the tunnel up, the node becomes
`unknown`. The panel waits for at least one probe to pass traffic before sending
`node.recovered`. A probe error also leaves the incident open.

Prometheus exposes `awg_probe_online` for each non-revoked probe (1 online, 0 pending or offline).

## Every entry and exit address

Open **Address checks** in a node's menu, on either the Nodes page or the overview. Entries are
the node's primary public IP plus public IPv4 addresses discovered on all its interfaces, checked
on the fleet's AWG port. Each check completes a real handshake and fetches through the tunnel.
An address being present on the host does not mean its provider routes inbound traffic to it.

Exits are the addresses reported on the node's egress interface. Each probe gets a separate hidden
client per node and exit, pinned to that source address in the ordinary bundle. Checks start only
after the node acknowledges the revision containing that peer and its SNAT rule. The probe fetches
an IP echo service through the tunnel, showing the observed source and refusing success if it
differs from the expected address. For a host behind NAT, the expected address is the agent's
outside observation when available; without one, the check reports the observed address without
claiming to verify the upstream translation.

Every address shows its own results per probe. `traffic flows` means at least one current probe
passed the check; `check failed` means all usable current checks failed. Old results, probe errors,
and an exit whose entry could not handshake read as `no current evidence`. Failures and recoveries
produce events and use the configured notification channels. These checks do not change pins or
choose a different entry: automatic failover still judges the node's primary public IP.

Upgrade both node agents and probes to discover and check all addresses. Each probe/exit needs a
free address in the fleet subnet; a full subnet leaves unallocated exits waiting without disturbing
existing clients. Checks run sequentially and publish immediately. With many failing addresses a
scan takes longer; size `AWG_PROBE_STALE_SECONDS` to cover a full scan. Configs are refreshed before
each check so a long scan does not keep using the identity from before a rotation. Entry checks
do not need extra peers. `AWG_PROBE_EGRESS_CHECK_URLS=none` disables exit checks and removes their
dedicated peers on the next assignment fetch. Per-address results are latest-state diagnostics;
the availability history continues to describe the primary path.

## Availability history

**Nodes → Availability → Checks** lists individual panel assessments and probe results, newest
first. Each row shows when the panel recorded it, the node, the source and the result. Probe
rows also show the handshake, target address, latency and any details the probe reported.
Filter by node or source, show issues only, or jump to checks before a local date and time.

**Summary** shows one row per node over the same windows as the Traffic page. History collected
before the check journal was added is available in Summary as hourly counts.

Each bucket is coloured by the worst state that occurred in it rather than by the most common one,
because an hour that was blocked for ten minutes is an hour worth seeing, and averaging it away is
how a flapping node comes to look fine. An hour the panel recorded nothing in - it was restarted,
or had only just been installed - is drawn as a gap and counts towards nothing: "no evidence" and
"not healthy" are different answers, and a share is only ever taken over the checks that ran.

The minute after a [rotation](security.md) is left out for the same reason. For up to one probe
round afterwards every probe is still speaking the previous wire format, so no handshake completes
anywhere and the fleet would otherwise be recorded as blocked while nothing was wrong with any of
it. The cards still show what the probes see during that minute - the grace period is what keeps
anything from being done about it - but the history keeps no block the panel caused itself, and
records nothing in its place: a window filtered down to the checks that went well would claim an
uptime the evidence does not support.

Below the summary rows, the same window **per probe** shows where failures were observed.
A node no probe reaches and a node only the office probe reaches are different
problems with different fixes. The handshake count beside it separates the two kinds of block -
handshakes that complete with no traffic behind them are DPI or broken egress, handshakes that
never complete are the address or the port.

### Clearing it

When the record is wrong rather than merely old, **Clear** in the card's header drops all of it, and
the menu on a node's row in **Summary** drops that node's alone. A rotation no longer leaves a mark, but other
reasons outlive it: a probe whose own uplink was down records the nodes it could not reach as
unreachable, a node rebuilt under its old row carries the blocks of the host it no longer is, and a
rotation made before this version left a fleet-wide notch that is still in the record. What a
bucket holds is a count, not the checks behind it, so there is nothing to correct in place - only
the claim to withdraw.

It touches the panel's record and nothing else: no node hears about it, the fleet revision does not
move, every client keeps its config, and the states on the cards are judged from current evidence
either way. Recording starts again on the next check. On a pair it clears the panel you are on - a
standby replicates the history forwards from a cursor and keeps what it already holds, so if you
promote it later, clear it again there.

It is recorded from the failover rounds, so the numbers are the same verdicts the cards show, from
the same evaluator. `AWG_AVAILABILITY_RETENTION_DAYS` decides how long it is kept, and `0` records
none - the states on the cards are judged live and keep working either way. It is a separate knob
from the traffic retention on purpose: that one is a decision about holding a record of people, and
it has nothing to say about whether the panel may remember which of your own nodes was blocked last
week.


---

[← Using the panel](panel.md) · [Documentation](../README.md) · [A second panel →](panel-pair.md)
