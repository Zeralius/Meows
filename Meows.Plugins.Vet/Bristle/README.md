# Bristle

*Knows before you do.*

What each drive says about its own health, and whether it is getting worse. A page of
[Vet](../README.md), with its settings under the id `meows.bristle`.

## What it reads

Every drive keeps a record about itself. Bristle reads it every six hours while Meows runs and keeps
one reading a day, for a little over two years, in `drives.json` in its own folder. It needs no
administrator rights and opens each drive in a way that can neither read nor write its contents.

| Number | NVMe | SATA |
|---|---|---|
| Temperature, running time | yes | yes |
| Rated life used, amount written | yes | no, every maker counts it differently |
| Bad sectors replaced, sectors waiting to be read again, cable errors | no | yes |
| Unreadable errors | yes | yes |

USB cases often pass none of this on. The drive is then listed as one that does not tell.

## When it warns

- The drive itself says it expects to fail.
- It has sectors it cannot read right now.
- Bad sectors or unreadable errors have grown in the last thirty days.
- 90 % of the rated life is used.
- It is hot: from 60 °C for a hard disk, from 80 °C for an SSD.

An old count that stands still is only noted. New cable errors are noted too, because they usually mean
the cable rather than the drive.

## What it cannot do

Some drives fail without any warning, so this does not replace a backup.
[Nest](../../Meows.Plugins.Nest/README.md) looks after what cannot be downloaded again. Bristle changes
nothing on a drive and starts no self-test.
