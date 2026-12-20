# lem.ledger.git

The bundled `git` ledger store provider (spec §12.5, T302d; docs/modules/ledger.md, "Git store"): the
decision ledger's settled history as files in the workspace, for git to carry between clones. A native
extension on the public SDK only (`ledger-store`, a privileged contribution type).

| | |
|---|---|
| Opt-in | a `.lem/ledger` directory in the workspace (`lem ledger init` makes it, T302e); without it `Open` gives `None` |
| Layout | `.lem/ledger/<decision id>/<64 hex digits of the hash>.json`: the stored event as indented JSON and a final newline (`GitLayout`) |
| Writes | a temporary file `.<name>.tmp` beside the target, then a move that fails if the target exists: a file is never overwritten; the store never stages or commits |
| Refused | events naming a path-shaped repository id (`/`, `\`, `:` or a leading `~`), and decision ids or hashes that are not a file name of the layout |
| Reads | every file under a decision's directory, verified (`Codecs.readStored`) and ordered topologically; bad files are skipped and listed in `LedgerPage.Skipped` |
| Watch | wakes on the store's own appends, and lists the directory again every 2 s for files a checkout or pull brought |

What to export is the host's choice (`Export.exportable`, T302e); the store keeps the events it is given.
Its tests are `tests/Lem.Ext.LedgerGit.Tests` (the `LedgerStoreConformance` suite in temporary directories,
refusals, never-rewritten files, skipped and CRLF files, and the architecture checks).
