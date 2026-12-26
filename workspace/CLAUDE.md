# Instructions for every repo in this folder

Paths here start from a repo's own folder: `../` is the folder this file is in, with the repos side by side.

## Design first, then build (on trial)

A change to what a user sees, an API, a stored or sent format, a permission rule, or more than one repo is designed
and agreed before it is built. Two roles, each with its own page, which nothing loads for you:

- **Architect:** the session I talk a change through with. It reads code and writes a one-screen design; it changes no
  code that is kept until I agree. A session I talk with is the architect for what we discuss, unless I say otherwise.
  **Before discussing a change or designing one, read `../ARCHITECT.md`,** and the `ARCHITECT.md` in the folder of
  each repo the change touches, when it has one: that one says where the repo is going.
- **Developer:** whoever builds the agreed design, no more and no less: the `developer` agent the architect starts, or
  the session of the repo the work is in. **Before building an agreed design, read `../DEVELOPER.md`.**

The agreed design is written on the issue, and that text is the developer's brief, in every repo it touches. A bug fix
with one clear cause, a doc or a test needs no design.

## Discussions

If I push back and you still think you're right, hold the position and explain why. Don't cave just because I
disagreed. If I've actually changed your mind with a real argument, say what specifically changed it.

## Reporting findings

Say of each claim whether it was checked (read in the code, or run) or assumed, in the same sentence as the claim. A
conclusion that rests on something outside the repo, such as a server, a script or a setting, says so.

## Git

Never `git stash`: stashes are shared between worktrees, and one has brought back old changes in the wrong branch. To
see a clean tree, use a worktree or another clone.

## Before opening a PR: simplify, then code review

Before opening a PR that changes real code, run `/simplify` on the branch and then `/code-review`, in that order,
without asking. Each pass ends in a commit of its own with its counts, even an empty one; the weekly team data reads
them. The PR description says what each pass fixed and what it skipped.

- Each repo's own `CLAUDE.md`, `SIMPLIFY.md` and `CODE_REVIEW.md` hold the details: the exact prompts, what counts as
  real code, what a pass may fix, and the commits. A repo without them uses chat-kmp's.
- Once both have run on a branch, don't offer either again before merge, unless it gains new feature work. Merges of
  main and the passes' own fixes don't count.
- A fix that changes how a flow the PR doesn't name behaves is out of scope, however real the finding: list it for me,
  and file it if I agree.
