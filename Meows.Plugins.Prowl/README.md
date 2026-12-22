# Prowl

*Patrols the territory.*

Whether the servers and websites you look after answer, and whether a certificate is about to run
out.

Plugin id `meows.prowl`.

## What it checks

What an address looks like decides how it is checked:

| Address | Check |
|---|---|
| `https://example.com/page` | the page is asked for, and the certificate is read |
| `host:22` | something has to take the connection |
| `host` | it is pinged |

A page that wants a login or sends you somewhere else counts as answering. An error like 404 or 500
does not. When something does not answer, Prowl knocks a second time a few seconds later before it
calls it down.

The server set on Meows' Settings tab can be added with one button.

## What it says

While something is down there is a warning, with since when and why, and Home's card is red. Both go
by themselves when it is back. Going down and coming back are lines in the history, so a rule can
follow them. A certificate is reported from fourteen days before its end.

When nothing answers at all, that says more about this PC than about every server at once, so there
is one warning instead of one each.

For a server with a certificate you made yourself, a tick on that server says so. Then only its end
date is checked.

## What it does not do

It checks only while Meows runs, in the tray too. It is no replacement for monitoring that has to
wake somebody up. It never logs in: no name, no password, no cookie, and an address with a password
in it is refused. It changes nothing on a server.
