# Work tracks widget

Recent work across your GitHub repositories, grouped into sections you name (for example one per client or programme):
per repository its last push, and per branch with commits in the last days (30 by default) the time of its newest
commit, how far it is ahead of / behind the default branch, its last commit subject, the task ids (`RL-nn`, `DEP-nn`,
`D-nn`, `X-nn`) in the branch name and in the branch's own commits, and (tap a branch) the first 8 lines of `HANDOFF.md`
on that branch. Branches idle for 24 hours (adjustable) are dimmed.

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

   To add a repository later, add it to its section's line and save. Repositories with recent activity that are in no
   section appear under **Other** with their full name, ready to copy (turn Other off in the widget's options).

Options: **Days to show** (1–90, 30 by default), **Dim branches idle for (hours)** (24), **Show active repositories in no
section (Other)**, **Show the first lines of HANDOFF.md**.

## How it asks GitHub

Every 3 minutes, only while an enabled page has the widget, two GraphQL requests through `gh api graphql`:

1. **Discovery**: the 30 repositories of the signed-in account (its own and its organisations') with the newest pushes,
   plus every repository a section lists (also other owners'); for each its default branch, last push, and the name and
   commit date of up to 100 branches. This finds every recent branch whatever order GitHub lists them in.
2. **Details**, only for the branches with commits in the window (other than the default branch): ahead / behind,
   recent commit subjects, `HANDOFF.md`. At most 20 branches per repository and 150 in all; the rest are counted as
   "+N more branches".

- Owner, repository and branch names are sent as GraphQL variables, never pasted into the query.
- GitHub's rate limit comes back with every answer: when fewer than a tenth of the hourly points are left, the next
  poll waits for the reset. Failed polls back off from 3 minutes to an hour and keep the last list on the phone.
- The panel's Refresh (and `/api/refresh`) polls at once, at most every 30 seconds.
- If GitHub's API lacks a field the details request uses (`Commit.file` for HANDOFF.md, `Ref.compare` for
  ahead/behind), the agent asks again without it and the widget says which part is off.

## What reaches the phone

`GET /api/work/tracks` (the paired phone over USB or Wi-Fi, like the rest of `/api/work`) returns the agent's last
snapshot; a phone request never calls GitHub. Repositories in no section are sent only while a widget shows Other; the
HANDOFF.md lines only while a widget shows them. Everything is drawn as plain text.

## Limits

- "Last commit", not "last push", per branch: GitHub keeps no push time on a branch. A re-push of old commits looks as
  old as the commits.
- A push straight to the default branch shows as the repository's "pushed … ago", not as a branch row.
- A repository with more than 100 branches says so: a recent branch beyond the first 100 may be missing.
- Archived repositories are left out unless a section lists them.
