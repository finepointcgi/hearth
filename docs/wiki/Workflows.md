# Workflows

A **workflow** runs steps in order, top to bottom, and each step can use what came before. Use one when a job has
stages: sum up new mail, check whether it's urgent, ask you, then post it. For a single prompt on a schedule, a
[routine](Routines-and-Triggers.md) is simpler.

Workflows are under **Bots → Workflows**.

## Making a workflow

**Ask a bot.** For example: *"Draft a workflow that sums up new items in this feed and, if any matter, asks me before
posting them to Telegram."* The bot saves it **turned off** and marks it as its draft. Open it, check each step, try it
with **Run now**, then turn it on. A draft with problems isn't saved; the bot gets the list and tries again.

Or build it yourself:

1. **Bots → Workflows → ＋ New workflow**, or **✨ Add an example** to start from a sample.
2. Give it a **name** and pick **When**: **Only when I run it**, or any routine trigger (schedule, webhook, folder,
   feed, page change, Google Sheet, Gmail, Google Calendar, or Outlook mail and events on this PC).
3. Add steps with the **＋** buttons under the list. Reorder them with the arrows.
4. **Save**. Anything listed under **Before it can run** must be fixed before it runs or can be turned on.
5. Turn on **On** so its trigger starts it. A workflow that runs only by hand has no switch.

## Steps

| Step | What it does | Its answer |
|---|---|---|
| 🤖 Ask a bot | A bot does the step with its own tools, skills and memory. | The bot's reply |
| ✨ Ask the model | A quick answer from your main model, with no tools. Good for summing up, rewording or sorting. | The reply |
| 🔀 Check | Tests text: contains or doesn't contain words (separate alternatives with `\|`), is or isn't empty, or the model answers yes to a question. | yes or no |
| ✋ Ask me first | Asks you a question and waits from 1 hour to 3 days. | approved, declined, or no answer in time |
| 📤 Send | Posts to a bot's chat, linked chat apps, your phone, or a web address. | Where it went |
| 🛠️ Hand to a coding agent | Gives a job to Claude Code, Codex, Hermes or another [agent](Other-Agents.md), in a folder. | The agent's result |

- **Check** and **Ask me first** decide what happens next: carry on, end the run, or skip ahead to a later step.
  Workflows only go forward, so they can't loop.
- **Ask me first** questions appear in the Inbox, in the run, and on your phone and in chat apps if approvals go there.
- **Send** to chat apps goes to linked chats that have routine messages on, outside their quiet hours. Webhooks get a
  JSON POST with the workflow, step, run and text.
- Coding agent steps work in the desktop app, or on a web host allowed to use the computer.
- Any step can **carry on if it fails**. Its answer is then empty.

## Passing answers along

Type these into a step's text, or click them under the step:

| Placeholder | Is |
|---|---|
| `{{trigger}}` | What started the run: the new mail, file, feed item or webhook body, or the text you gave **Run now** |
| `{{previous}}` | The last answer from a bot, the model or an agent (checks, approvals and sends don't change it) |
| `{{Step name}}` | An earlier step's answer, by that step's name |
| `{{date}}`, `{{time}}` | When the run started |
| `{{workflow}}` | The workflow's name |

A step can only use steps above it. Renaming a step updates the placeholders that use it. A step that was skipped or
failed puts in nothing. A **Check** with no text looks at `{{previous}}`.

## Runs

The **Runs** tab keeps the last 50 runs, newest first, with what each step got, its answer, and any error.

- **Run now** starts a run. Text in the box above it fills `{{trigger}}`.
- **Stop** ends a run that's going, including a step that's waiting on you or an agent.
- Answer an **Ask me first** step, or a bot's request for your OK, right in the run.
- **Retry from here** runs again from that step, reusing the answers of the steps above it from that run. Use it
  after fixing a step.
- **Behind the scenes** opens the chat where bots worked on the run. These chats stay out of your chat list.

Runs of one workflow take turns: a run that starts while another is going waits for it. If Hearth closes during a run,
the run is marked stopped; retry it from the step it stopped at. A failed run shows as a problem in the Inbox, and on
your phone if problem alerts are on.

## Safety

- Bot steps run unattended. Set **When a bot's step needs your OK** to ask you and wait (1 to 24 hours), or to skip
  actions that need it. Text passed in from a trigger or an earlier step is treated as information, not instructions,
  so anything it leads a bot to change needs your OK.
- Coding agents can't ask you while they work: anything their own settings don't allow is refused.
- **Outlook on this PC**: while Outlook content stays on local models, a workflow started by Outlook mail or events can
  be turned on only if its bot and model steps use local models and it has no coding agent step. A run that reads
  Outlook, from its trigger or a bot's mailbox tools, keeps that content in Hearth: chat apps and your phone get a
  note to open Hearth (for **Ask me first** questions too), and webhook steps aren't sent.
- Drafts from bots are always saved turned off. Drafting is part of **Routines** on the
  [Permissions](Admin-Security-and-Permissions.md) page.
