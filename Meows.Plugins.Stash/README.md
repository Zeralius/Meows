# Stash

Asset library: finds a model, sound, font or texture in a collected folder, says what its licence
is, and copies it into a project with the licence line written.

Plugin id `meows.stash`.

## What it needs

A library folder with two things in it:

- **`_index/`**, one text file per pack, one line per file. A file inside an archive is written
  `<archive> :: <path inside>`. Lines starting with `#` are skipped.
- **`_CATALOG.md`**, markdown tables with a *Path* and a *Status* column, and *Pack*, *Licence*
  and *Credit* where known. Paths are in backticks. ✅ is usable, ⚠️ is check first, ⛔ is never.

Without a catalogue the search still works, and everything is *not in the catalogue*.

## What it does

Every word has to be in the path, in any order, archives included. Names that match come first,
then the usable ones. The index is read through on every search and nothing is kept in memory;
120 MB of it takes about a second.

The longest catalogue folder a file is under decides its standing. A file under none is *not in
the catalogue*, which is never the same as usable. A top folder with *DO NOT USE* or *personal
use* in its name is never for a project, whatever the tables say, and one marked *unconfirmed* is
at best to be checked. Folders whose line in the folder map begins with *Private*, and any
`Testers` folder, are left out of every search.

**Copy and note the licence** puts the chosen files into a folder of a project, out of a zip or a
`.unitypackage` where they are in one, and adds one line per pack to the project's
`docs/LICENSES.md` or `LICENSES.md`. The line is fitted to the columns that table already has; a
project without one gets a new table. The project is the nearest folder above with a `.git` or a
register. 7z and rar need 7-Zip installed.

## What it refuses to do

It never writes into the library, never overwrites a file in a project, and never copies what the
catalogue forbids. What the catalogue does not vouch for asks first, and goes into the register
marked to be checked. It does not judge licences: it repeats what the catalogue says.
