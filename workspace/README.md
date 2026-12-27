# Workspace: how Claude Code sessions work across the Homebase repos

Homebase is several repos side by side in one folder (odin-core, chat-kmp, odin-js, filesync, ...). Claude Code loads the
`CLAUDE.md` of the folder above a repo too, so rules for every repo go there. They're kept here and linked into place:

| File | Linked as | What it is |
|---|---|---|
| `CLAUDE.md` | `<your folder>/CLAUDE.md` | rules for every repo, loaded in every session |
| `ARCHITECT.md` | `<your folder>/ARCHITECT.md` | how a change is designed and agreed before it's built |
| `DEVELOPER.md` | `<your folder>/DEVELOPER.md` | how an agreed design is built |
| `agents/developer.md` | `~/.claude/agents/developer.md` | the agent an architect starts to build one |

Run once, in the folder your repos are in (macOS, Linux):

```bash
ln -s odin-core/workspace/{CLAUDE,ARCHITECT,DEVELOPER}.md .
mkdir -p ~/.claude/agents
ln -s "$PWD/odin-core/workspace/agents/developer.md" ~/.claude/agents/
```

`ln` stops at a file you already have there: move it away first. Restart open sessions afterwards.

- **The links show the branch your odin-core has checked out.** On a branch from before this folder they lead nowhere, and
  sessions run without the rules.
- **Windows** makes links only in developer mode. Without it, give your folder a `CLAUDE.md` with the one line
  `@odin-core/workspace/CLAUDE.md`, and copy the other three files to the places above.
- **A repo that is itself a link to somewhere else** doesn't get the rules: Claude Code goes by its real folder.
- **To change a rule,** open a PR here.
