# Backlog

Which game to play next: backlog, ratings and a picker.

Plugin id `meows.backlog`.

## Pages

Since 6.2.0 Backlog is *Games*, in two pages: **What next**, which is everything below, and
**[Larder](Larder/README.md)**, every installed Steam game by size and when it was last played.
Larder was a plugin of its own until then; its settings now live under Backlog's folder, in
`meows.larder`, and it is in the Everyday group with Backlog rather than with the disk tools.

Since 6.3.0 the third page is **[Screenshot](Screenshot/README.md)**, screenshots sorted by game.
Its settings are in `meows.screenshot`, and its job is still `Meows.exe --do screenshot.scan`.

## What it does

Reads Steam's own manifests (the same ones Larder reads) and folds every installed game into
a pile: waiting, playing, shelved or done, with a rating once it can be given one and a note
for anything worth remembering. New arrivals land on the pile by themselves; nothing ever
leaves it by itself, not even a game that is no longer installed. "Pick for me" draws one
weighted game for tonight — unrated counts double, a star counts once, and what is already
being played gets one extra — and says it out loud. A game Steam never heard of can be added
by hand; it has no size and no played time, and keeps them that way.

A rule can ask for a pick (`backlog.pick`), and `Meows.exe --do backlog.pick` says tonight's
game with no window. Every pick, start and finish is a line in the History tab.

## What it refuses to do

No playtime tracking (manifests do not carry hours), no achievements, no store integration,
and nothing is ever uninstalled from here: forgetting what the pile thought never touches a
game folder.
