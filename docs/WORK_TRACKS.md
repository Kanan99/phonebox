# Work tracks widget

Shows, per GitHub repository, the branches pushed in the last 7 days: the time of the newest commit, how far each branch is
ahead of / behind the main branch, its last commit subject, the task ids (`RL-nn`, `DEP-nn`, `D-nn`, `X-nn`) in the branch
name and in the branch's own commits, and (tap a branch) the first 8 lines of `HANDOFF.md` on that branch. Branches with no
commit for 24 hours are dimmed.

It is meant for work done in cloud coding sessions, which never show up as local sessions: each one pushes a branch, so
the branches are the trail.

## Set-up

1. Install the GitHub CLI on the computer running PhoneBox and sign in: `gh auth login`. The account needs read access to
   the repositories (private ones included).
2. Settings › Pages: add the **Work tracks** widget (AI & code) and list the repositories, one per line:

   ```
   owner/name | main branch | display name | project number
   ```

   Only `owner/name` is required; the main branch defaults to `main` and the display name to the repository's name. The
   project number orders the groups and is shown before the name. Lines starting with `#` are ignored. A line that cannot
   be used is shown on the widget with the reason.

## How it asks GitHub

- One GraphQL request (through `gh api graphql`) every 3 minutes, for all listed repositories, only while an enabled page
  has the widget. At most 10 repositories and the 30 most recently committed branches per repository.
- Owner, repository and branch names are sent as GraphQL variables, never pasted into the query.
- GitHub's rate limit comes back with every answer: when fewer than a tenth of the hourly points are left, the next poll
  waits for the reset. Failed polls back off from 3 minutes to an hour and keep the last list on the phone.
- The panel's Refresh (and `/api/refresh`) polls at once, at most every 30 seconds.
- If GitHub's API lacks a field the request uses (`Commit.file` for HANDOFF.md, `Ref.compare` for ahead/behind), the
  agent asks again without it and the widget says which part is off.

## What reaches the phone

`GET /api/work/tracks` (the paired phone over USB or Wi-Fi, like the rest of `/api/work`) returns the agent's last
snapshot; a phone request never calls GitHub. The HANDOFF.md lines are sent only while a widget has **Show the first lines
of HANDOFF.md** on. Everything is drawn as plain text.

## Limits

- "Last commit", not "last push": GitHub keeps no push time on a branch. A branch whose newest commit is older than its
  push (a re-push of old commits) looks older than it is.
- Branch order relies on GitHub sorting `refs/heads` by commit date. When it does not, or a repository has more than 30
  branches with recent ones beyond the cut, the count shows `+`.
