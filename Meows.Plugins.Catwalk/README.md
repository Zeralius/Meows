# Catwalk

*Everything that has to be right before it goes on show.*

How far each game is from its release, what is still missing for it, and what the agents working on
it want to know from you, with room to answer.

Plugin id `meows.catwalk`.

## Release

A project counts when it has a `docs/RELEASE.md`. Catwalk reads the file as it is written:

| In the plan | Read as |
|---|---|
| `- [ ]`, `- [~]`, `- [x]` | a step that is open, begun or done |
| `**Z**`, `**A**`, `**Z+A**`, `D:` in front of it | who does it. `A` is an agent, any other letter is a person |
| a heading or a bold line with *next* and *step* in it | the numbered list below it is the next steps |

It shows the next steps, the open steps that need a person (a tick shows the agents' too), and two
checks, made when you open the project:

- **Licences.** The project's `LICENSES.md` is read for rows without a clear licence and for rows out
  of a pack your asset library's catalogue forbids or wants checked. Folders with sounds or fonts the
  list does not name are pointed out. That last one is a hint: a list may cover them in other words.
- **Store pictures.** For Steam and itch.io, whether each picture is there at the size the store asks
  for, measured from the file and not taken from its name. Looked for in `store`, `docs/store` and
  `docs/steam`.

Projects come from the Workload Hub when it runs, and from any folder you add. A second working copy
of a repository (a git worktree) is left out, so a game is listed once.

## Open for you

The Workload Hub is a separate program that keeps what agents want from a person: a decision, a test,
a chore. When it runs on this machine, Catwalk lists them for every project, the ones that hold a
project up first.

- **Send answer** takes the question off the hub's board with your words. The next agent on that
  project reads them. Sending does not start one.
- **Take it back** puts the last one back, with what you wrote.
- A question a Claude session ended on is answered in that session, so there is a button to open it.
- An answer you have not sent stays, also over a restart.

Projects put aside on the hub are listed last, and their questions are not in the total.

## What it does not do

It never writes into a project: no ticking of steps, no edits to a licence list. It never answers
anything by itself. It talks to the hub on `127.0.0.1` and to nothing else. It cannot tell whether a
licence is right or a picture is good.
