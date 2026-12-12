# Telegram delivery through awg-notifier

Choose a trusted host with HTTPS access to both Control and the Telegram Bot API.
The container polls Control. It needs no inbound ports, TUN, network capabilities, VPN keys
or node enrollment. It can read alert text, including names and addresses, and acknowledge alerts.

## On Control

1. Generate a dedicated secret with `openssl rand -hex 32`. Set `AWG_NOTIFIER_TOKEN` in
   the panel environment file and transfer it securely to the sender.
2. Remove `AWG_NOTIFY_TELEGRAM_BOT_TOKEN` and `AWG_NOTIFY_TELEGRAM_CHAT_ID` on Control
   to avoid parallel direct delivery. The webhook can stay enabled.
3. Upgrade Control and recreate its container using the existing environment file and data volume.
   To build from this checkout, add `--build` to `docker compose ... up -d`.
   Forward Authorization through the proxy for POSTs to `/api/v1/notifier/claim` and `/api/v1/notifier/ack`.

## On the sender

Run these commands from the same project revision. You can build elsewhere and load the
image on the sender. Make sure the image supports `AWG_ROLE=notifier`.

```sh
docker build -f docker/node.Dockerfile -t awg-node:local .
umask 077
cp -n .env.notifier.example .env.notifier
```

Add `AWG_NODE_IMAGE=awg-node:local` to `.env.notifier`. Fill in `AWG_CONTROL_URL`
(e.g. `https://panel.example.com`), the same `AWG_NOTIFIER_TOKEN`, bot token and chat ID.
Keep the secret separate from VPN enrollment tokens. Rotate it on both sides if exposed.

```sh
docker compose --env-file .env.notifier -f compose.notifier.yaml up -d
docker logs -f awg-notifier
```

Look for `awg-notifier` under **Automatic failover → Notifications**. Press **Test** and check
the chat. Control confirms processing the request. The sender logs
`Telegram notification acknowledged` after delivery and acknowledgement.

## Retries and HA

The default poll interval is 5 seconds (`AWG_POLL_INTERVAL_SECONDS`). SQLite stores each
job with a 60-second lease. A lost acknowledgement can cause duplicate delivery.
After seven days the panel stops serving the message and deletes it on the next enqueue.
Messages are truncated to 4096 characters. A second sender with the same settings on
another host shares the queue.

The queue is local to each panel and is excluded from replication. A standby refuses
sender requests until promoted. Configure the secret on both panels and use the moving
panel address for the sender. Use an independent channel to detect a panel outage.
