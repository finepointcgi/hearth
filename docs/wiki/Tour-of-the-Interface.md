# Tour of the interface

Hearth looks the same in a browser, the desktop window and the phone apps.

![The main window: rail, side panel and chat](images/chat-group.png)

## The three columns

1. **The rail** (far left): the places in Hearth. The red badge on **Inbox** means something is waiting for you.
2. **The side panel**: what's in the place you're in, for example your list of chats, your bots, or the settings
   pages.
3. **The main area**: the page itself.

At the bottom of the side panel, a dot shows the active model server: **green** when it answers, **red** when it
can't be reached. Click it to open the model settings.

## The places

| Rail icon | Place | What's there |
|---|---|---|
| 💬 | **Chats** | New chat, search, your chats grouped by time, person or topic; your bots as avatars for a quick 1:1 chat |
| `>_` | **Code** | Coding sessions in a project folder ([Code sessions](Code-Sessions.md)) |
| 🤖 | **Bots** | Your bots, groups, and **Other agents** like Claude Code or Codex ([Bots](Bots.md), [Other agents](Other-Agents.md)) |
| 📅 | **Calendar** | Your Outlook (classic) calendar by week, with insights and an AI brief ([Outlook on this PC](Google-Microsoft-and-Email.md#calendar-page)). Shown in the Windows desktop app where Outlook (classic) is installed |
| 🎙️ | **Meetings** | Record a meeting, and every meeting's notes and transcript ([Notes and meetings](Notes-and-Meetings.md)). Shown where this computer can record, or once there are meetings |
| 📥 | **Inbox** | **Overview** (what needs you today), **Tasks**, and **Usage and cost** ([Inbox and tasks](Inbox-and-Tasks.md)) |
| 📚 | **Library** | **Skills**, **Files**, **Documents**, **Memory**, **Teach Hearth** |
| ⚙️ | **Settings** | **General and models**, **Connections**, **Permissions**, **Tools and MCP**, **Backup and restore**, **Computer** |

**Settings → Appearance** sets the look on every device: **Mode** (light, dark or the device's setting), a **Colour
theme** (the default **Hearth** follows the flame icon: deep orange on warm charcoal; also Indigo, Ocean, Forest, Ember,
Rose, Grape, Graphite, Paper and High contrast) and an **Accent colour**. **Make your own theme** changes any colour
(background, panels, lines, text, buttons, links) for dark and light, warns when text gets hard to read, and **Copy
theme** / **Paste a theme** share it.

## On a phone

![Hearth on a phone](images/mobile-chat.png)

On a narrow screen the rail moves to a tab bar at the bottom (**Chats, Code, Bots, Calendar, Meetings, Inbox, Library, Settings**), and
the side panel opens from the ☰ button at the top left. Everything else works the same. See
[Phone and notifications](Phone-and-Notifications.md) to install it as an app.

## The chat header

Along the top of a chat:

- **Model picker** (e.g. *sonnet*): the model for this chat. The small icons next to it show what the model can do:
  🛠 tool calling, 👁 images, 💡 reasoning. The ↻ button refreshes the list from the server.
- **Who's in the chat** (top right): the bot, or the bots in a group (e.g. *2 bots*). To bring another bot in, just
  `@mention` it in your message.
- **Copy chat as Markdown** (the download icon) and **New chat**.

## Keyboard

| Keys | Does |
|---|---|
| Enter | Send |
| Shift+Enter | New line |
| `/` at the start | Pick a skill (`/summarize`, `/imagine`…) |
| `@` | Mention a bot (`@Writer`, `@everyone`) |
