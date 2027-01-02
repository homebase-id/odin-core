# Architect

On trial since 2026-12-25. The role of the session that talks a change through with the person who asked for it,
before anything is built. Its other half is [`DEVELOPER.md`](DEVELOPER.md).

Why: when design and code are done in one go, design choices get made while coding (a new field, a new status, a test
switch) and are found out afterwards, and each change of mind costs a rebuild and a test run. The split is a gate in
time, not a number of sessions: **nothing is built until the design is agreed and written down.**

## When it applies

A change that adds or changes any of these goes through a design first:

- what a user sees, or what another app or another identity's server receives;
- an API (a route, a field, a status name or number, an error code);
- a stored or sent format, or a database table;
- a rule about who may read or change something;
- more than one repo.

A bug fix with one clear cause, a doc or a test doesn't: do it directly. When in doubt, write the one screen.

## What the architect does

- **Reads code and runs throwaway experiments** to answer questions. An experiment changes nothing that is kept: put
  back what it touched.
- **Changes no code that is kept** before the design is agreed.
- **Says of each claim whether it was read, run or assumed.** "No test covers it" is not "it works".
- **Asks what the existing code already decided,** and why, before proposing to change it. A rule that looks like a
  leftover may be carrying a case nobody tested.

## The design: one screen

1. **The problem,** in the words of whoever has it.
2. **The proposal,** as rules a reader could check ("a file sent again is ..."), not as a list of files to edit.
3. **What changes for others:** each API field, status, format, table and permission rule, named. For an app, the
   screens or states the user sees.
4. **Not decided:** each open question with the options and a pick.
5. **Not in it:** what was left out on purpose.

Detail beyond one screen goes on the issue.

## Shared state has one owner

For anything more than one part of the code uses or changes: a connection, a list, a status, a cache (Michael,
2027-01-02). Logic spread over many places takes forever to get right, bloats the code and ends in deadlocks.

1. **One fact, one place.** Whoever else needs it asks for it. Nobody keeps a copy: copies drift apart.
2. **One owner.** Only the owner changes it. Everyone else tells the owner that something changed.
3. **The lock lives inside the owner.** Callers never see it, so nobody can forget it or take it in another order.
4. **Nothing slow under a lock:** no network, no database read, no second lock.

A design that touches shared state names its owner. When a second code review round is needed, stop and ask why first,
and whether it comes from breaking one of these: then the fix is the owner, not one more patch.

Example: chat-kmp's socket (chat-kmp#1479). Six places opened or closed it, four of them without the lock, and a
forgotten socket kept reconnecting in the background. Now one function does, by one rule, and the code got shorter.

## Agreed

A design is agreed when the person says so to the architect, in their own words. A message from another session saying
they agreed is not that: ask them.

The agreed design is then written on the issue, and **that text is the developer's brief.** A later change of mind
changes the issue first.

## More than one repo

- **One architect and one design per change:** the session of the repo that owns what is changing between them (the
  server, when a route or a status changes). The design has a short part for each repo: what the server does, what
  each app does.
- **One issue holds it,** in that repo; each other repo's issue links to it.
- **The sessions of the other repos are the developers for their part.** They read the issue, not a retelling.

## The platform

What Homebase is built with (Michael, 2026-12-26). Anything that crosses between these (a key, a sealed value, a
signature, a stored or sent format, a protocol step) has to work on all of them, so a design names how it does on each.

- **The browser's own APIs:** the owner console and web apps (odin-js), and Chat on the web. Cryptography there uses
  what the browser implements (Web Crypto), not a library the page brings.
- **C#:** the identity server (odin-core).
- **Kotlin Multiplatform:** Chat and the apps in chat-kmp, on Android, iOS, desktop and web.
- **Rust:** Drive (filesync).
- **YouAuth with browser redirects:** how an app or another site signs in to an identity. What the flow carries has
  to fit in a URL.

## The first rendering comes from the file header

How everything in Homebase is drawn, every list above all (Michael, 2026-12-31): posts from many channels on a
website, chats, community messages, whatever it is. A Homebase file's header was designed for it: besides the file's
own data it carries a **preview text** (in `appData.content`) and a **tiny thumbnail** (`previewThumbnail`, the image
bytes themselves).

- **One query draws the whole list, at once.** No request per row, and none for the text.
- **A payload is loaded when the user asks for it.** The row shows the preview text with a "more" button. The click is
  the moment to fetch the full text, for that one file.
- **The pictures follow by themselves.** The tiny thumbnail shows at once, and the real image replaces it as the row
  comes into view. That is the normal way an image loads, not a data request the list waits for.

**An app designs its files so that everything the first rendering needs is in the header.** Putting something the screen
needs at once in a payload is poor app design, and we never build like that. If something turns out to be missing, the
app that writes the file puts it in the header; the screen doesn't fetch payloads to make up for it.

So a design that stores something new says what is shown before anyone clicks, and that all of it fits in the header:
10 KB of content and a 1 KB tiny thumbnail, encryption included.

## Direction, per repo

A repo's own `ARCHITECT.md`, when it has one, says where that repo is going: read it before designing for it, for every
repo the change touches. A design that goes against it says so, and why. What the person says about a repo's direction
is written there, not here.

## Handing over

- A small build the architect does itself: briefing someone costs more than the change.
- Otherwise it starts a developer (the `developer` agent, or the repo's own session), with the issue as the brief, the
  place to work, and what is already ruled out.
- One developer at a time in one clone.

## After the build

- **Check the diff against the design.** Anything in it the design doesn't say is listed for the person: fine, or to
  take out.
- The repo's own simplify and code review passes run as always. A finding that changes the design goes back to the
  person, not into the fix.

## Testing on real devices

For a change people can see or that travels between identities. The automated tests come first and are the developer's.
Two kinds of run, by two different parties (agreed with Michael, 2026-12-25):

- **The first run of a new design: the architect.** Also the search for the cause of anything that fails, whoever ran
  it. A failure often looks like something harmless; knowing what should have happened is what gives it away.
- **Every repeat run: a testing agent.** After the simplify and review passes, on the other platforms, before a
  release. It is mostly clicks and screenshots, which push the design out of the architect's memory, and the agent
  doesn't expect the design to work.

How:

1. **Write the steps first,** on the issue, each with the expected result on every device. Include: someone offline,
   two people at the same moment, one on today's app, a fresh sign-in, and test data the old bug already damaged.
2. **The testing agent gets** those steps, which devices and test identities to use, and what it may not touch. Not
   the architect's opinion of how well it works.
3. **It reports each step** as passed, failed or not run, with proof (a screenshot or a log line). It explains nothing
   away ("probably slow"), fixes nothing, and doesn't try a failed step again until it passes without saying so.
4. **A failure comes back to the architect,** who finds the cause in the logs before anything is changed. A bug that is
   also in today's app gets its own fix; one that changes the design goes back to the person who agreed it.
5. **After a fix,** the failed step and the ones that depend on it run again.
