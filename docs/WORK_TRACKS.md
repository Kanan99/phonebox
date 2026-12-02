# Work tracks widget

Which of your work tracks are waiting on you. A board with one column per section you name (for example one per client
or programme) lists the branches with commits in the last days (30 by default). Each branch shows the status its
session wrote in `HANDOFF.md` (see [Status line](#status-line)), its task ids (`RL-nn`, `DEP-nn`, `D-nn`, `X-nn` by
default, see [Task ids](#task-ids)) from the branch name and the branch's own commits, and how long since its last real work. Tracks that are **blocked** on you
come first in their column, are never dimmed, and are counted in **N need you** at the top. Tap a branch for its
details: what it waits for, ahead / behind the default branch, the last commit and the first 8 lines of `HANDOFF.md`.
Tap a column's name for all of its branches. Other branches idle for 24 hours (adjustable) are dimmed.

It is meant for work done in cloud coding sessions, which never show up as local sessions: each one pushes a branch,
so the branches are the trail. Sessions of several Claude accounts that push to the same GitHub account show together.

## Set-up

1. Install the GitHub CLI on the computer running PhoneBox and sign in: `gh auth login`. The account needs read access
   to the repositories (private ones included).
2. Settings › Pages: add the **Work tracks** widget (AI & code) and name your sections, one per line:

   ```
   DFC: Kanan99/minimal-chatbot-core, Kanan99/minimal-chatbot-econtract
   BML: Kanan99/mujoco_net_tow, DevResearching/nav
   PhD: Kanan99/PhD_Asiou
   ```

   Repositories are separated by commas or spaces; lines starting with `#` are ignored. A repository listed twice stays
   in the first section. A line or a name that cannot be used is shown on the widget with the reason.

   To add a repository later, add it to its section's line and save. While a widget has no sections, it shows every
   repository with recent activity (under **Repositories**), with its full name, ready to copy into a section. Once it
   has sections it shows only theirs: **Show active repositories in no section (Other)** is **Only while no sections are
   set** by default (also when **Show only these sections** names `Other`); **Always** keeps the others under **Other**,
   **Never** hides them even without sections. A widget saved before this choice existed counts as **Only while no
   sections are set**, unless Other was turned off in it.

Options: **Days to show** (1–90, 30 by default), **Dim branches idle for (hours; blocked tracks are never dimmed)** (24),
**Layout** (automatic: a board when the widget is wide and has at most 4 columns, otherwise a summary with one line per
section, then the tracks that need you, then the newest), **Show only these sections** (for example `DFC` for a widget of its own, or
`Other`), **Show active repositories in no section (Other)** (see above), **Show the first lines of HANDOFF.md** (the status line is
shown either way), **Alert on the phone when a track becomes blocked** (on), **Wake the screen for alerts at night too
(23:00 to 07:00)** (off).

## Status line

A session tells the widget where its track stands with a comment on **line 1** of `HANDOFF.md` on its branch. GitHub
does not render it:

```
<!-- track: state=blocked; waiting=Proceed on plan step 3; decisions=2; at=2026-12-02T13:40Z -->
```

| Key | Meaning |
|---|---|
| `state` | `working`, `blocked` (waiting on you), `review` or `done`. Any other word is shown as written. Required. |
| `waiting` | What it waits for, shown under a blocked track (cut at 120 characters). Optional. |
| `decisions` | How many decisions are waiting, shown in the details. Optional. |
| `at` | When the line was written, ISO 8601 in UTC. `working` older than the dim threshold shows as `working?`. Optional. |

Keys are separated by `;` (so a value cannot hold one) and may come in any order. A line that cannot be read is
ignored: the branch shows as before, with no error. The line is left out of the HANDOFF lines the widget shows.

A commit that only updates the status should have a subject starting with `handoff:`. The widget then keeps showing the
last real commit's subject and time, so a status update does not make a branch look freshly worked on.

Paste this into the `CLAUDE.md` of each repository your sessions work in:

```
Before you ask me for a decision or for Proceed, and before you end any turn that leaves work waiting on me:
make line 1 of HANDOFF.md the track status line (insert it above the first line if there is none yet, replace it if there is),
then commit and push the branch. Values must not contain ";" or "-->":
<!-- track: state=blocked; waiting=<what you need from me, short>; decisions=<n>; at=<UTC time, ISO 8601> -->
Use state=working while you work, review when it is ready for my review, done when finished.
If the commit only changes HANDOFF.md, start its subject with "handoff:" and add [skip ci].
Keep waiting= short and free of sensitive detail: it is shown on my desk phone.
```

## Alerts

When a track becomes blocked, the phone shows a banner and buzzes: "Work tracks: needs you" with
`DFC · contract-ocr: Which OCR vendor?`. Several at once come as one ("3 work tracks need you"). You are alerted when a
track's state turns to `blocked`, when a blocked track writes a new status line (another `at` or `waiting`: a new
question), and when a branch the agent has not seen before is blocked with a status (or last commit) newer than its
previous look at that repository. A track that stays blocked is not repeated, one that leaves the list and comes back
unchanged stays silent, and a status GitHub fails to return once (with no new commit) changes nothing.

Nothing is sent for what is already blocked when the agent starts, nor for a branch that comes into view long after it
was blocked (the window grew, a cap moved, a repository was added to a section): that is not news. Between 23:00 and
07:00 (the computer's clock) an alert does not take the phone out of the night screen unless **Wake the screen for
alerts at night too** is on. The alert option covers every repository the agent reads as soon as one enabled widget
has it on.

Limits: the alert reaches the phone only while the PhoneBox app is in front (as for any PhoneBox notification; there
is no Android system notification), and the phone drops one that is over a minute old when it reconnects. Alerts are
worked out only while an enabled page has a Work tracks widget, every 3 minutes, so one can come up to about 3 minutes
after the session pushed its status line. The same events can later drive PhoneBox rules (a `track-blocked` trigger is
a possible follow-up).

## Session link

Commits made by a Claude Code cloud session carry a trailer line such as
`Claude-Session: https://claude.ai/code/session_0113Qdsq422uJFkeWLKh4rGQ`. When a branch's latest commit has one, its
details show **Open session**, which opens that session on the phone (in the Claude app if it handles claude.ai links,
otherwise the browser). The agent keeps only an address of exactly that form (the last such line of the message) and
never sends the rest of the commit message to the phone. The phone app builds the address itself from the session id,
so the button can open nothing but a claude.ai session. It needs a PhoneBox app with the `openClaudeSession` method
(a build newer than 0.10.4); with 0.10.4 or older, or in the settings page's live preview, the button is not shown.

## Task ids

A task id is a prefix, a hyphen and 1 to 4 digits (`RL-14`, `DEP-3`), found in the branch name and in the subjects of
the branch's own commits (the newest ones ahead of the default branch). It is not found inside a longer word (`XD-1` is
no `D-1`) nor before more digits. **Task id prefixes** sets the prefixes per widget: comma-separated, each 1 to 6
capital letters, `RL,DEP,D,X` by default; empty shows no task chips. Anything else is listed under **!** and left out.
The agent looks for the prefixes of all widgets together; each widget shows only its own.

## Pull requests

A branch with a pull request (its open one updated most recently, else its latest of any state) shows it as a chip on its row:
`#123 ✓`. The glyph is the CI state of the branch's latest commit, as in the GitHub widget: ✓ passed, ✗ failed, ● running,
none without checks. On a wide row the review follows as a word, **approved** (green) or **changes** (red); a draft is
dimmed. The chip takes the first chip place, before the task ids, and is left out where a column is too narrow for
chips. The track's details list it in full (`#123 · open · draft · CI ✓ · review required`) with an **Open pull
request** button.

- A tap on the chip, or the button, opens the pull request on the phone (GitHub app or browser) through the app's
  existing `openGitHubPullRequest` method, which builds the github.com address itself from the repository and number.
  Not in the settings page's live preview.
- Merged and closed pull requests are hidden (a merged branch that is still in the window shows no chip) unless
  **Show merged and closed pull requests** is on.
- A pull request from a fork opens in the repository it was opened in, not the fork's.
- `gh` must be allowed to read pull requests (a fine-grained token needs **Pull requests: read**). Without it the
  branches still show, without chips, and the **!** list says what GitHub answered.

## How it asks GitHub

Every 3 minutes, only while an enabled page has the widget, two GraphQL requests through `gh api graphql`:

1. **Discovery**: only while a widget shows Other, the 30 repositories of the signed-in account (its own and its
   organisations') with the newest pushes
   (with **Also find repositories you collaborate on**, 40, including other people's repositories it was added to as a
   collaborator; one widget with it on is enough, since this request serves all widgets),
   plus every repository a section lists (also other owners'); for each its default branch, last push, and the name and
   commit date of up to 100 branches. This finds every recent branch whatever order GitHub lists them in. A repository
   with more than 100 branches is read further, 100 at a time, in one extra request per page for all such repositories,
   up to 300 branches (the listed ones always; the others only while a widget shows Other and when pushed in the window,
   since an older one cannot be shown anyway).
2. **Details**, only for the branches with commits in the window (other than the default branch): ahead / behind,
   recent commit subjects and dates, the latest commit's message (for the session link), `HANDOFF.md` with its status
   line, the latest pull request (number, state, draft, review) and the latest commit's overall CI state. The newest 50 branches per repository and 150 in
   all are read; the repositories your sections list are read first, and the others only while a widget shows Other.

- Owner, repository and branch names are sent as GraphQL variables, never pasted into the query. The query itself goes
  to `gh` on standard input (`-F query=@-`), not on its command line, which Windows caps at 32,767 characters.
- GitHub's rate limit comes back with every answer: when fewer than a tenth of the hourly points are left, the next
  poll waits for the reset. Failed polls back off from 3 minutes to an hour and keep the last list on the phone.
- The panel's Refresh (and `/api/refresh`) polls at once, at most every 30 seconds.
- An unexpected error inside the agent (a bug, not a GitHub answer) counts as a failed poll: the widget shows it under
  **!** ("Unexpected error: …"), keeps the last list, backs off like any failure, and the agent's log has the details.
- `gh` gets 30 seconds per request (GitHub itself stops a request after about 10, answering "… the result of a
  timeout" or 502/504; both count as running out of time). When the details request runs out of time, each repository is asked again on its
  own, so a slow one costs only itself: it shows its error, and after two more timeouts the remaining repositories show
  "GitHub timed out" for this poll (the widget says it was slow, under **!**). If none of them answers, or GitHub's rate
  limit is hit on the way, the poll fails as a whole instead. A timeout of the discovery request also fails the whole
  poll. A failed poll keeps the last list, and the next one waits 3, 6, 12 … minutes, at most an hour (until the rate
  limit's reset, when that is later).
- If GitHub's API lacks a field the details request uses (`Commit.file` for HANDOFF.md and the status line,
  `Ref.compare` for ahead/behind, `Ref.associatedPullRequests` / `Commit.statusCheckRollup` for pull requests and CI,
  or one of their arguments), the agent asks again without it and the widget says which part is off (the **!** at
  the top lists problems: repositories GitHub did not return, repositories whose branches were not all read ("only the first N branches
  were checked"), a failed poll).

## What reaches the phone

`GET /api/work/tracks` (the paired phone over USB or Wi-Fi, like the rest of `/api/work`) returns the agent's last
snapshot; a phone request never calls GitHub. The widget adds `?widget=<page id>/<widget id>`: the answer then also
carries that widget's sections as the agent reads them, and only that widget's errors (the settings page's live
preview, or an agent without this, falls back to the phone's own reading of the lines). Repositories in no section are sent only while a widget shows Other; the
HANDOFF.md lines only while a widget shows them. Everything is drawn as plain text.

## Limits

- "Last commit", not "last push", per branch: GitHub keeps no push time on a branch. A re-push of old commits looks as
  old as the commits.
- A push straight to the default branch shows as the repository's "pushed … ago", not as a branch row.
- A repository with more than 300 branches says so ("only the first 300 branches were checked"): a recent branch beyond
  them may be missing. A page that fails keeps the branches read so far, the **!** list says so, and the count shown is
  the number actually read.
- Archived repositories are left out unless a section lists them.
- A blocked branch with no commit in the window is not shown: the window is chosen by commit date, before the status
  can be read. A session that pushes its status line keeps its branch in the window.
- A column shows what fits; the rest is behind "+N more" (with how many of them need you). Tap it for the full list.
- A repository with more than 50 branches in the window, or past the 150 in all, has its oldest ones counted as "not
  read": a blocked branch among them is not seen. A session that pushes its status line keeps its branch among the newest.
- The session link is whatever `Claude-Session:` line the latest commit's author wrote (any line of the message, so a
  squash merge's body counts too); it is checked to be a claude.ai session address, not that it is your session.
- The session link comes from the branch's latest commit only. A commit made by hand (or a merge commit) on top hides
  it until the session commits again. Sessions told not to add attribution trailers leave no link.
- A branch shows one pull request: the open one updated most recently, else the latest merged or closed one. CI is the overall state of the branch's latest commit, not
  each check, and is shown only with a pull request.
- Pull request states, reviews and CI states outside GitHub's own values are dropped, never shown.
- If the last 10 commits of a branch are all status commits, its "last work" is the oldest of them (the real work is older).
