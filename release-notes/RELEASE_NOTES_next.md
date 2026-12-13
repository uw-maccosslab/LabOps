# LabOps vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. The release workflow publishes this file as
the GitHub Release description and fails if it is missing.

## New Features

## Bug Fixes

- Claude asks for permission far less often, and ticking "Allow steps that use ... until LabOps
  closes" now sticks. Before, a step that added one small helper (`echo`, `base64`, `grep`,
  `head`) to a program you had already allowed asked again, so the same `gh` lookup could ask three
  times in a row. Those helpers no longer need an answer when they stay inside the repository or
  the conversation's attachments. Reading anywhere else on the computer, or writing a file with
  them, still asks.
- A connector's look-up tools are allowed together. Ticking the box for one Gmail search also
  covers getting threads and messages, where before each asked separately. Sending or drafting
  still asks on its own.
- A step that fed a short script to Python (`python - <<'EOF'`) is now remembered by the programs
  it runs. Before, every line of the script counted as a program, so the step asked every time.

## Performance

## Breaking Changes
