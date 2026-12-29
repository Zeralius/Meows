# Tongue

*Licks the words off.*

Finds pictures and scans by the words in them: the error message in a screenshot, the bill from two
years ago.

Plugin id `meows.tongue`.

## What it does

Add the folders to search, subfolders included. While Meows runs, Tongue reads every picture and PDF
in them once, one at a time and the newest first, and again only when a file changes. Then type a few
words. Ctrl+K finds the same.

It reads PNG, JPEG, BMP, GIF, TIFF, WebP, HEIC when Windows can open it, and the first 30 pages of a
PDF.

Recognised text is a guess. Letters that look alike (l and I, O and 0, rn and m) count as the same,
so a word read slightly wrong is still found. Exact hits come first. Handwriting mostly does not work.

## Where the words are

The recognition is the one Windows has built in, for the languages set up in Windows. It runs on this
PC and nothing is sent anywhere.

The text is kept **unencrypted** in `%APPDATA%\Meows\plugins\meows.tongue\texts.jsonl`. Think of
that before adding a folder with papers nobody else on this account should be able to search. Taking a
folder off the list deletes its words from that file.

## What it does not do

It never writes, renames or moves anything in your folders. Files that are only in the cloud (OneDrive)
are skipped, since reading one would download it; the tab says how many there were. A folder on a drive
that is not plugged in keeps its words.
