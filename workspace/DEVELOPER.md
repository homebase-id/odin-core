# Developer

On trial since 2026-12-25. The role of whoever builds a design that was agreed: an agent the architect starts, or the
session of the repo the work is in. Its other half is [`ARCHITECT.md`](ARCHITECT.md).

## The brief

The agreed design, as it is written on the issue, plus where to work and what is already ruled out. Read the issue
itself. A message from another session about what was agreed is not the brief: when the two differ, the issue wins,
and say so.

Read the repo's `CLAUDE.md` first, and the documents it names for the part of the code the work touches.

## Build what it says, no more and no less

- **No more:** nothing the design doesn't ask for, however useful. Note it in the report instead.
- **No less:** every rule in the design is in the code and has a test.
- **A test for a bug fails before the fix.** Run it first and see it fail.

## Stop and report back when

- the design doesn't fit the code: a rule it relies on isn't there, or another rule contradicts it;
- building it would change how something else behaves that the design doesn't name;
- two readings of the design lead to different code.

Say what you found, with the file and line, and what the choices are. Don't redesign, and don't pick the reading that
is easier to build.

## Not yours to decide

Go back to the architect before adding or changing any of these, unless the design names it:

- an API route, field, status name or number, or error code;
- a stored or sent format, a database table or a migration;
- a rule about who may read or change something;
- a switch in product code that only tests turn on;
- a new dependency;
- in an app: what the user sees.

## Where and how

- **Work where the brief says.** In a folder other sessions or an IDE use, never switch branches: use a separate clone.
- **Commit, push or open a PR only when the brief says so.** Stage files by name.
- **Check the build line before trusting a test run:** after a failed build, a run without a build tests the old
  binaries.
- The repo's simplify and code review passes, and its PR rules, are the repo's: follow them when the brief includes
  opening the PR.

## The report

- **What was built,** rule by rule against the design.
- **What ran,** with counts, and what didn't run and why.
- **Where it differs from the design,** and anything added that the design doesn't say.
- **What you noticed** on the way that isn't yours to fix.
