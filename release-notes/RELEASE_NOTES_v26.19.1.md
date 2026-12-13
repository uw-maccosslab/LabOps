# LabOps v26.19.1

Claude asked for permission far less often, and ticking "Allow steps that use ... until LabOps
closes" stuck instead of asking again for nearly the same step.

## Bug Fixes

- Fixed Claude asking again for a step that only added a small helper (`echo`, `base64`, `grep`,
  `head`) to a program already allowed, so the same `gh` lookup could ask three times in a row.
  Those helpers no longer needed an answer when they stayed inside the repository or the
  conversation's attachments. Reading anywhere else on the computer, writing a file, or a step
  that hid where it reads (a changed folder, a variable, a shell expansion) still asked.
- Fixed each Gmail look-up asking on its own. A connector's look-up tools were allowed together,
  so ticking the box for one Gmail search also covered getting threads and messages. Sending or
  drafting still asked on its own.
- Fixed a step that fed a short script to Python (`python - <<'EOF'`) asking every time, because
  every line of the script counted as a program. It was remembered by the programs it runs.
