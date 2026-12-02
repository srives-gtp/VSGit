# vsg (VSGit)

A stand-alone Git client modeled on Visual Studio's **Git Changes** window and diff view.

```
vsg [path]        open the repository containing path (default: current folder, then the last one used)
build.cmd         builds dist\vsg.exe (needs the .NET 10 Desktop Runtime)
```

## Git Changes (right side)
- Repository picker (recent repos, "Open repository..."), branch picker (switches branch), Fetch, Pull, Push, Sync, and a "..." menu (refresh, repository browser, new branch, open in Explorer / command prompt).
- Incoming/outgoing counts and **View all commits** (opens the repository browser).
- Commit message, **Commit All / Commit Staged** split button: Commit, Commit and Push, Commit and Sync, Stash All (`--include-untracked`), Stash All and Keep Staged (`--keep-index`). **Amend** loads the last message. Ctrl+Enter commits.
- **Staged Changes / Changes / Stashes** tree with compressed folders. Hover a row for **Undo** and **Stage (+) / Unstage (-)**.
- **Click or double-click** a file: side-by-side diff. **Right-click > Open**: the file alone, no comparison. Right-click also has Stage/Unstage, Undo, Open in Default Editor, Copy Path, Open Containing Folder.
- Stashes: double-click to see their files; right-click to Apply, Pop or Drop.
- Refreshes on its own when files change (F5 forces it).

## Diff (left side)
- Unstaged file: Index vs Working tree. Staged file: HEAD vs Index (as in Visual Studio).
- Synced scrolling, removed/added line and word highlighting, padding for missing lines, real line numbers, previous/next change (Shift+F8 / F8), change counters, Stage/Unstage and Undo for the shown file, line ending and encoding in the status bar.

## Repository browser
Branches and tags on the left (local, `remotes/origin`, tags; filterable). History of the selected branch on the right with incoming/outgoing, filter, and Fetch/Pull/Push/Sync. Double-click a branch to check it out; double-click a commit to see its files and diffs.

## Safety
- Undo always asks first. Modified files are restored with git. **New files are moved to the Recycle Bin**, not deleted.
- Every action is a plain `git` command run in the repository, so behavior matches the command line and your git config (hooks, credential manager, pull settings).

## Not included (yet)
Staging individual hunks or lines, editing in the diff view, a multi-lane commit graph (history shows a single line), several repositories open at once, merge-conflict resolution UI.
