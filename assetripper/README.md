# Local game asset exports

Export assets from your own game installation. Git ignores generated files in this directory.

## UnityPy exports

The exporter lives in [YourBuddy](https://github.com/bytenull1/yourbuddy-inhl). See the
UnityPy exports section of `assetripper/README.md` in that checkout for commands to extract
textures, the English text table and static models.

Run `tools/unityscene.py` from NPC.Core for scene hierarchy and references. Keep its
serialized layouts in sync with the YourBuddy copy when updating the reader.

## Existing AssetRipper exports

Older checkouts may have AssetRipper exports under `assetripper/unity/` or
`assetripper/primary/`. For those existing exports, `python tools/cleanexports.py`
previews moves and duplicate cleanup. Add `--apply` to apply the changes.
