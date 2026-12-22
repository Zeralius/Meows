# Burrow

Leftovers, a page of [Scent](../README.md): the folders in `%APPDATA%`, `%LOCALAPPDATA%` and
`%PROGRAMDATA%` that nothing on the machine seems to own any more.

Page id `meows.burrow`; its settings are in `meows.scent/meows.burrow/`.

## How it decides

The careful way round. A folder is owned when its name resembles an installed program, its
publisher, a running program, something on the PATH, or something that starts with Windows. Windows'
own folders and those of tools that never had an uninstall entry are known by name. Only what is
left is shown, as one of three:

| | |
|---|---|
| Probably left over | no program inside and nothing changed for half a year |
| Perhaps left over | changed since, or there is a program inside, which could be a portable one |
| Looks like saved games | save files, Steam's cloud note, or a folder named after a Steam account |

`LocalLow` is not looked in at all, because Unity games keep their saves there.

## What it refuses to do

There is no button for all of them. One folder at a time goes to the Recycle Bin, and the History
tab can put it back. *Not a leftover* takes a folder off the list for good.
