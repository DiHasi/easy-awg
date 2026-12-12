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

Install Docker on the sender and create a protected environment file.

```sh
umask 077
mkdir -p ~/awg-notifier
cd ~/awg-notifier
touch notifier.env
chmod 600 notifier.env
nano notifier.env
```

Fill in the file with the panel URL, shared secret, bot token and chat ID:

```env
AWG_CONTROL_URL=https://panel.example.com
AWG_NOTIFIER_TOKEN=panel_shared_secret
AWG_NOTIFY_TELEGRAM_BOT_TOKEN=bot_token
AWG_NOTIFY_TELEGRAM_CHAT_ID=chat_id
```

Keep the secret separate from VPN enrollment tokens. Rotate it on both sides if exposed.

```sh
docker run -d --name awg-notifier --restart unless-stopped --user 1654:1654 --cap-drop ALL --security-opt no-new-privileges:true --env-file ./notifier.env -e AWG_ROLE=notifier dihasi/awg-node:1.20.0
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
