# Chatting

![A chat with a finished reply](images/chat-solo.png)

## Sending a message

Type in the box at the bottom and press **Enter**. Replies stream in as they're written. While a reply is running, the
send button turns into **■ Stop** (or press **Esc**). On a touch screen, **Enter** starts a new line; tap ↑ to send.

You can keep typing while it answers: press **Enter** and your message waits above the box, then sends itself when the
reply finishes. ✎ puts a waiting message back in the box to change it; ✕ removes it.

Under the box, a line tells you where the message goes: *Sent to a cloud model · Claude Code · Regular mode*, or
*Runs on your own hardware* for local models.

**Suggested next message.** After a reply, the model guesses what you'll ask next and shows it in the empty box. Press
**Tab** (or click **Tab** in the box) to use it, then change it or send it. Typing anything hides it. It's one short
extra request to the model after each reply; turn it off under **Settings → Models → Suggest your next message**.

### Composer buttons

| Button | What it does |
|---|---|
| ＋ **Add files** | Add images (for vision models, up to 10 per message), documents (PDF, Word, Excel, PowerPoint, text, code) or [recordings](Voice-and-Images.md#voice-memos-and-recordings), which are transcribed. Files up to 16,000 characters of text go into the message; longer ones are added to your [Documents](Documents-and-Files.md) and searched. Images are shrunk on your device before sending. You can also paste an image into the box. |
| **Tools** (options) | Opens the options menu, below. |
| 🎙 **Dictate** | Speak instead of typing. |
| 🎧 **Talk hands-free** | A live voice conversation. See [Voice and images](Voice-and-Images.md). |
| ↑ **Send** / ■ **Stop** | Send, or stop the reply that's running (**Esc**). While a reply runs, ↑ queues your next message. |

### Attach a web page or a linked file

Type `@` and an address or a path in your message to attach what's there:

- `@https://example.com/page` attaches the page's text.
- `@C:\Projects\notes.md`, `@/path/to/file` or `@~/file` attaches a file from a [linked folder](Documents-and-Files.md).
  Type `@` and two or more letters of a file's name to pick from matches. A path can't contain spaces.

A message can have up to 5 pages and 10 files this way. Hearth uses the first 16,000 characters of each.

### The options menu

- **Tools** — *Search, files, memory, skills, MCP…* With tools on, the model can call tools: search the web, read a
  page, do exact math, remember facts, use skills, message other bots, and anything your bots' abilities allow. Each
  tool call appears as a card you can expand. Anything that changes things or runs code asks you first.
- **Think first** — for reasoning models (`qwen3`, `deepseek-r1`, Claude…). The model thinks before answering; the
  thinking is shown under a collapsible **Thought process**.
- **DeepSearch** — multi-step web research: several searches, reading pages, with numbered sources [1] [2] you can
  click. Needs a SearXNG address in **Settings → Web and images**.
- **Personality** — *Regular*, *Fun* (sarcastic and irreverent), *Concise*, *Coder*, *Tutor*, or your own. Shown in
  chats without bots; a bot has its own personality.

## Under every reply

![Reply actions and stats](images/chat-group.png)

A row of small buttons appears under each answer, followed by the model name, speed (tokens per second) and size:

| Button | What it does |
|---|---|
| **Copy** | Copy the reply as Markdown. |
| 🔊 **Read aloud** | Speak the reply. |
| ↻ **Regenerate** | On the last reply: ask again for a different answer. The earlier answer is kept: **‹ 1 / 2 ›** switches between them. |
| 👎 **That's wrong** | Tell Hearth what was wrong (e.g. *"The report goes to Sarah, not Sam"*). It fixes the cause: a memory, a skill, or its instructions. |
| ⚡ **Save as skill** | Save *how* this was done as a skill so it's done the same way next time. See [Skills](Skills.md). |
| ⏱ **Steps and timing** | How the reply was made: each model call and tool, with time and tokens, plus getting ready when that took a while. |
| ⑂ **Branch from here** | Open a new chat with everything up to this reply, to try another direction. The original doesn't change; the new chat links back to it. |

The model name after the buttons is the one that answered. If a [backup server](Admin-Model-Servers.md#backup-servers)
stepped in, that's its model. A reply that failed keeps its explanation, so it's still there when you reopen the chat.

Some replies also show:

- **🧠 Learned** — what Hearth took away from this reply (a fact about you, a person, a preference). **Undo** takes it
  back. If it contradicts something Hearth knew, choose **The new one**, **What it knew** or **Both are true**.
- **Drew on** — the memories, skills and people that shaped this answer.
- **Checked against the sources and corrected** — what Hearth fixed after checking the answer. Click to see it.
- **How the team got here** — in a group, the steps the bots took before the final answer.
- **Preview** and **Download** — for [Office files and PDFs](Documents-and-Files.md) the bot made or changed.
- **Make it a routine** or **Make it a skill** — an offer when you keep asking for the same thing. **Not now** turns it
  down.

When a bot works through a plan, a **Plan** list above the message box shows the steps and how many are done.

Under messages you sent: **Copy**, **Edit** (change it and **Save & submit**; the earlier version and everything after
it are kept, and **‹ ›** switches back) and **⚡ Save this prompt as a reusable skill**.

## What replies can contain

- Markdown: headings, lists, **tables**, quotes.
- Code blocks with a **Copy** button. `html` and `svg` blocks get a **Preview** (sandboxed); `csv` blocks get a
  **Table** view.
- Math: `$…$`, `$$…$$`, `\(…\)` and `\[…\]` are drawn as formulas.
- Diagrams: ` ```mermaid ` blocks are drawn as pictures once the reply finishes. **Code** shows the source.
- Images made with `/imagine` or the image tool.
- Source chips when web search or DeepSearch was used.

For safety, raw HTML from a model and non-web links are not rendered. Math and diagrams are drawn by libraries that
ship with Hearth (KaTeX and Mermaid); nothing is loaded from the internet.

## Compare two models

Click **Compare** in the chat header and pick a second model next to the first. Each message you send is then answered
by both, one after the other, side by side. **Keep this one** keeps an answer; the other stays as an earlier version
(**‹ ›**). ✕ stops comparing. Compare shows when you have two or more models, in chats without bots.

## Temporary chats

On a new chat, click **Temporary** (in the top bar) before you send, or press **Ctrl+K** and pick **New temporary
chat**. A temporary chat isn't saved, doesn't show in the side panel or chat search, and nothing is learned from it.
It's deleted when you leave it. Long files you add go into the message (cut to fit) instead of your
[Documents](Documents-and-Files.md).

## Ask about your screen

In the Windows desktop app, press **Alt+Shift+H** in any app. The screen freezes and dims: drag over the part you want,
or click for the whole screen. **Esc** or a right-click cancels. Hearth opens a new chat with the picture in the message
box; type your question and send. (An open temporary chat takes the picture itself.)

Hearth captures nothing until you press the shortcut, and sends nothing until you press **Send**.

**Hide parts before you send.** Click the crossed-out eye on a picture in the message box, then drag over anything
private. **Hide it** (or **Hide them**) covers those parts in black for good, in the picture and in the text Hearth read
from it (that text is read again from the covered picture). **Undo** removes the last box and **Clear all** removes
every box; **Esc** or **Cancel** leaves the picture as it was. This works for pictures you paste or attach too.

- **Use a model that can see pictures.** If [Tesseract](https://github.com/tesseract-ocr/tesseract) is installed in its
  usual folder, Hearth also reads the text in the picture on this computer and adds it to the message.
- **Local models only.** Anything could be on your screen, so a chat with one of these pictures goes only to models on
  this computer or your network ([details](Admin-Security-and-Permissions.md#pictures-of-your-screen-stay-on-local-models)).
  Screenshots you attach or paste yourself aren't covered.
- **Settings → Desktop app** changes the shortcut or turns it off. You can also right-click the flame by the clock and
  choose **Ask about the screen**.

## Chatting with bots

- **One bot**: click its name under **Bots** at the top of the chat list (or open it from **Bots** in the rail). The
  chat header shows its name.
- **Several bots**: type `@Name` to bring a bot in, or `@everyone`. In a group, Hearth picks who should answer each
  message, or the people you mention answer. Bots can hand off to each other by mentioning a teammate.
- The bar above the box shows quick-mention chips for everyone in the chat.

![Two bots working in one chat](images/chat-group.png)

In this example, Mika (writer) drafts an invite and hands it to Vera (reviewer), who suggests two changes. See
[Bots and teams](Bots.md) for how this works and how to limit it.

## Saved prompts, skills and commands

Type `/` at the start of the box to pick a saved prompt or a [skill](Skills.md). **↑ ↓** move through the list;
**Enter** or **Tab** picks.

A **saved prompt** puts its text in the box. Its `{{blanks}}` are selected one at a time: type over one and press
**Tab** for the next. `{{date}}`, `{{time}}` and `{{weekday}}` fill themselves in. Make and change them in
**Library → Saved prompts**; **Add examples** gives you `/summarize`, `/reply`, `/explain` and `/proofread` to start
from.

For a skill, whatever follows the name is its input:

```
/summarize <paste your notes here>
/imagine a lighthouse at dusk, oil painting
```

`/imagine` needs [image generation](Voice-and-Images.md#generating-images) set up.

## Finding and organizing chats

- **Search chats** (top of the side panel) finds chats by title, topic or folder name. To search what was said, press
  **Ctrl+K** (⌘K on a Mac) and type at least three letters; it also finds bots, settings, files and more (see [Search
  everything](Tour-of-the-Interface.md#search-everything)).
- The selector next to it groups chats **By time**, **By person** (the bot you talked to) or **By topic**. Topics are
  set automatically after the first reply; change one with **⋯ → Set topic**.
- Hover a chat and click **⋯** for **Pin**, **Rename**, **Move to folder**, **Set topic** and **Delete**. Chats get a
  title automatically.
- **Folders**: **⋯ → Move to folder**, then type a new name or pick an existing folder. Folders show under Pinned. You
  can also drag a chat onto a folder. **⋯ → Take out of** removes it from its folder. Hover a folder for **+** (a new
  chat in it) and the gear (its [workspace settings](#program-workspaces)).
- Click a group header to fold it.

## Program workspaces

A chat folder can hold settings that every chat in it uses, so one program's or customer's work stays consistent. Hover
the folder in the side panel and click the gear, or open a chat started with the folder's **+**.

| Setting | What it does |
|---|---|
| **Instructions for every chat here** | Told to every bot in the folder's chats: the program and customer, contract number, words to use, who documents are for. Up to 8,000 characters. |
| **Bot for new chats here** | The bot a new chat in the folder goes to, in place of the usual default bot. |
| **Files folder** | A folder in Library → Files for the program (for example `programs/apollo`). Bots look there first and save there. **Create it** makes the folder. |
| **Word template**, **PowerPoint template** | The [company templates](Documents-and-Files.md#company-templates) for files made in these chats, in place of the company default. |
| **Marking for documents made here** | Printed at the top and bottom of every page of the Word, Excel, PowerPoint and PDF files made in these chats, in place of the app's marking. The app's banner doesn't change. When IT sets the marking (`HEARTH_MARKING`), that one is always used. |

**Rename the folder** moves its chats and settings to the new name. Settings save as you type. Workspaces belong to the
account that made them; on a shared server, each person sets up their own.

Chats are saved on the computer running Hearth (see [Backup](Admin-Backup-and-Restore.md)).
