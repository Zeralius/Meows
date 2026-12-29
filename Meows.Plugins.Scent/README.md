# Scent

Programs, in three pages: what is installed, what removed programs left behind
([Burrow](Burrow/README.md)), and what starts with Windows ([Flap](Flap/README.md)).

Plugin id `meows.scent`.

## Installed

The list Windows shows under Apps, with the columns it leaves out:

- **What it holds**, measured by walking its folder, not read from the registry, where the number
  is often wrong. An entry that names a whole drive, *Program Files* or a folder of Windows as its
  own says *size not known*.
- **When it was last opened**, from the list Explorer keeps for the Start menu. That knows what was
  opened by hand and nothing else, so a program it does not mention is *not known*, never *never*.
  Prefetch knows more, but only an administrator may read it.
- **Whether winget has a newer one.** Programs winget knows and the list does not are added. winget
  will not list anything until its source's terms are accepted, so Meows accepts those for the look.

Games a launcher installed are left out and counted; [Backlog](../Meows.Plugins.Backlog/README.md)
has Steam's.

**Update** asks winget to update that one program. A licence that has to be agreed to is not agreed
to for you; winget stops and its words are shown. **Uninstall** asks, then starts the program's own
uninstaller. Where the entry leads to none, Windows' list of apps opens instead.

Nothing is looked at until the page is first seen, so having it switched on costs the start nothing.

## What it refuses to do

No updating or uninstalling several at once, and no deleting of a program's folder.
