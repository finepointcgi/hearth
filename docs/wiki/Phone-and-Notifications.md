# Phone and notifications

Phone access and phone calls are in **Settings → Phone and remote access**. Phone notifications, quiet hours and the
daily summary are in **Settings → Notifications**.

![Settings → Phone and remote access](images/connections.png)

## Hearth on your phone (phone access)

The full Hearth app (chats, bots, tasks, approvals) works on your phone's browser and installs to the home screen like
an app.

> Phone access needs the web version of Hearth: the [background service or Docker](Admin-Installation-and-Hosting.md).
> The desktop window on its own can't be reached from a phone.

The **Phone access** card shows QR codes for your links:

- **In the Hearth app** — if you have the native Hearth app, scan this with your phone's camera and it opens
  connected.
- **In the browser** — scan, sign in, then **Share → Add to Home Screen** (iPhone) or **⋮ → Install app** (Android).

### Recommended: Tailscale (works anywhere, private, HTTPS)

1. Install [Tailscale](https://tailscale.com) on the computer running Hearth and on your phone, signed in to the same
   account.
2. On the computer, run once (5290 is the service's default port):
   ```bash
   tailscale serve --bg 5290
   ```
3. The card now shows **✓ Serving Hearth at https://…ts.net**. Open that link on your phone and add it to your home
   screen.

Hearth stays closed to your Wi-Fi and the internet; only your own devices on your tailnet can reach it. Setting a
password too is still a good idea.

### Public link with Cloudflare (no account)

A free Cloudflare quick tunnel gives Hearth an `https://…trycloudflare.com` link that opens from any browser, with
nothing to install on the phone.

1. Set a password or turn on [accounts](Admin-Security-and-Permissions.md). The link won't start without one, because
   anyone who has it reaches your sign-in page.
2. Install `cloudflared` on the computer running Hearth (on a Mac, `brew install cloudflared`). The Docker image doesn't
   include it.
3. On the **Phone access** card, open **Public link with Cloudflare** and click **Start the public link**. **Stop**
   closes it.

The link changes each time the tunnel starts. If you leave it on, it starts again with Hearth. **Send me the new link
when it changes** (on by default) sends it to your phone if [phone notifications](#phone-notifications-ntfy) are on.
After 10 wrong passwords from one address, sign-in from there is refused for 15 minutes.

### NetBird or your own WireGuard VPN

Both need Hearth to listen on your network with a password (see [Plain home-network
access](#plain-home-network-access)). The **Phone access** card has the steps.

- **NetBird** (open source): install it on the computer and your phone, signed in to the same account, then open the
  NetBird link on the card.
- **WireGuard**: turn on the WireGuard VPN server in your router, or run one at home (for example with PiVPN). With the
  VPN on, open the **Home network** link on the card.

### Plain home-network access

Install the service with a password, which also makes it listen on your network:

```bash
HEARTH_PASSWORD='pick-a-strong-one' scripts/install-service-macos.sh
```

(Docker: set `HEARTH_PASSWORD` in `docker-compose`.) If Hearth is reachable from your network **without** a password,
this card shows a red warning: anyone on your Wi-Fi could use your bots.

## Phone notifications (ntfy)

Approvals, heartbeat alerts, task milestones, bots following up, problems and the weekly recap, pushed to your phone
with the free [ntfy](https://ntfy.sh) app. Works even if Telegram is down.

1. Install ntfy on your phone (iPhone or Android).
2. In **Settings → Notifications**, in the **Phone notifications** card, scan the QR code to subscribe to your private
   topic (or add the topic in the app by hand).
3. Turn on the switch and **Send test**.
4. In **Open Hearth at**, enter the address your phone uses for Hearth, so tapping a notification opens it.

Each kind has its own switch. **Routine results** is off by default; the other kinds are on. Problems are sent at most
once every 10 minutes.

Messages are short by default, with no chat content, unless you turn on **Include details**. Chats with Outlook content
or a picture of the screen never send details. **New topic** makes a new private topic if the old one leaked.

ntfy.sh is a free public server. For full privacy run your own:

```bash
docker compose --profile ntfy up -d      # port 8082
```

then enter `http://<this machine>:8082` as the **Server** and subscribe the ntfy app to it. An access token, if your
server needs one, is stored encrypted.

## Quiet hours and daily summary

**Settings → Notifications → Quiet hours and daily summary** chooses when alerts reach your phone (ntfy) and the
[desktop app's alerts by the clock](Tour-of-the-Interface.md#the-flame-by-the-clock-windows-desktop-app).

- **Quiet hours** (off by default): no alerts **From** 10:00 PM **to** 7:00 AM, or the times you choose. **Still alert
  me when something needs my OK** (on by default) lets approvals through.
- **Daily summary** (off by default): one roundup a day instead of each alert, sent at 6:00 PM unless you change **Send
  it at**. For example: *Today in Hearth: 3 routine results and 1 problem.* It gives counts only, never titles or
  details. Approvals still come right away. During quiet hours it waits until they end. The summary goes to your phone;
  the desktop app's alerts by the clock don't show it.

On Windows, the [dock at the top of the screen](Tour-of-the-Interface.md#the-dock-at-the-top-of-the-screen-windows-desktop-app)
lists recent notifications, too. Quiet hours don't change it: it makes no sound and shows no pop-ups.

Chat apps have their own quiet hours, per chat (see [Chat apps](Chat-Apps.md)).

## Phone calls (Twilio)

In **Settings → Phone and remote access**. Call your bot on its own phone number, and let bots phone businesses for you
(each outgoing call needs your OK). Twilio turns speech into text and back; your bots do the talking.

1. Create a [Twilio](https://www.twilio.com) account and buy a phone number with Voice (about $1.15 a month; calls
   cost about 1–2¢ a minute plus speech).
2. In the Twilio Console, **Voice → Settings → Privacy & Security**, accept the *predictive and generative AI/ML
   features addendum* and save. This turns on ConversationRelay.
3. Give Hearth a public **https** address Twilio can reach, for example `tailscale funnel --bg 5290` or a Cloudflare
   Tunnel. Paste it into **Public https address**.
4. Paste your **Account SID**, **Auth Token** and **Twilio number** (they save by themselves), then click **Check**.
5. In the Console, open the number → *Voice configuration* → *A call comes in*: **Webhook**, HTTP POST,
   `https://your-address/phone/incoming`.
6. Tick **Phone calls on**. Pick which bot **Answers calls** and list **Who may call in** (your numbers,
   comma-separated).

Calls from any other number hear "this line is private" and are hung up. Under **Voice** you can pick the speech
language and a voice provider (Twilio's default, Google, Amazon, ElevenLabs).

## Native apps

There are native apps for iOS, Android, Windows and macOS built with .NET MAUI. They can run on their own (talking to a
model server on your network) or connect to your Hearth server.

The phone app asks for your server's address the first time; scanning the **In the Hearth app** code connects it. **Use
Hearth on this phone instead** runs it on its own. To change servers later, open **Settings → Switch server**. See
[Installation and hosting](Admin-Installation-and-Hosting.md#native-apps-maui).
