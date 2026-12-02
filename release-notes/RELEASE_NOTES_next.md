# LabOps vNEXT Release Notes

Working draft for the next release. Append entries in the same commit as each user-visible change;
rename to `RELEASE_NOTES_v{version}.md` at release time. The release workflow publishes this file as
the GitHub Release description and fails if it is missing.

## New Features

- **LabOps stopped checking sample information for identifying details.** Everyone with access to
  LabOps-Projects may see every sample detail, and the lab's human work is IRB-approved, so the
  identifier check was retired everywhere it ran. **Organize with Claude** and files attached in
  the chat no longer refused a sheet with names, record numbers, birth dates, email addresses or
  phone numbers, or with a column without a header, and saving no longer refused them either,
  mouse and other non-human samples included. Notes, step labels, protocol titles and deviations,
  and the wiki page's text could hold contact details. Free-text columns no longer raised warnings,
  and `labops projects review` was removed with them; `reviewed:` lists already in records were
  left alone and no longer did anything (`src/LabOps.Engines/Projects/FileChecks.cs`,
  `src/LabOps.App/ViewModels/ProjectsViewModel.cs`, `src/LabOps.App/ViewModels/ChatViewModel.cs`).
- **A collaborator's original file was kept in the project for the whole lab.** **Organize with
  Claude** copied the chosen sheet into the project's `metadata/received/` and committed it as
  "<project>: received <file>" before Claude started, instead of leaving it in the git-ignored
  `inbox/` on one computer. Spreadsheets, PDFs and documents could be committed anywhere in
  LabOps-Projects. Choosing a file whose name was already there asked before replacing it, and the
  earlier one stayed in the project's history.
- **Changes made outside LabOps could be reviewed and saved in the app.** A Claude session in a
  terminal, or `labops projects ...` run by hand, edited the projects' files but committed nothing,
  and **Sync now** only shared what was already saved, so the status bar could say "Projects: 9
  unsaved change(s)" with no way to save them short of git. The status bar gained **Review and
  save unsaved changes...**, which listed every unsaved file with what happened to it and a
  **Show change** link for its lines taken out and added. Records under `projects/` (records,
  `wiki.yaml`, sample tables, layouts) were ticked to start with; rule files (`CLAUDE.md`, skills,
  templates, the commit hook, GitHub workflows, `.gitignore`, the README) were listed apart, never
  ticked for you, and saved only after a second confirmation. **Check and save** ran the same check
  as any save, committed exactly the files chosen with a message naming them (for example
  `UTD-TG-Dura, 2026-12-GH-ASO-DIA: changes made outside LabOps`), shared them, and updated those
  projects' wiki pages. A change the check refused was reported, unstaged and left in the files.
- **The title bar showed the version**, for example "LabOps 26.18.2", so anyone reporting a problem
  could say which version they ran without opening **Logs**.

## Bug Fixes

- **A save no longer took along files staged outside LabOps.** Every save committed git's whole
  staging area, so a file someone had staged in a terminal (`git add CLAUDE.md`, say) was shared
  with the next step marked done, unseen. A save then committed only what it was asked to; anything
  else staged was unstaged and stayed changed on the computer.
- **Setting a change aside no longer erased edits outside the projects.** After a conflict, **Set
  your version aside** kept the projects' unsaved changes on the set-aside branch but reset every
  other file to GitHub's version, so an unsaved edit to `CLAUDE.md`, a skill, a template or the
  hook was lost. Those edits were then kept through the reset and stayed in their files, unsaved.
- **A refused save no longer spoke of identifying information.** When the projects' check refused
  a save (a record that did not parse, a file from `inbox/`, a link, a file over 25 MB), the message
  still said it had found information that must not be shared, left from the retired identifier
  check. It then said the check found problems in the files, and listed them.

## Performance

## Breaking Changes

- **The pre-commit check of LabOps-Projects kept only what keeps the repository usable.** It
  refused a record or `wiki.yaml` that did not parse, a file from `inbox/`, a link under
  `projects/`, and any file over 25 MB (GitHub refuses files over 100 MB, and every clone carries
  every version). LabOps-Projects' `check` workflow builds `labops` from the release its
  `min_app_version` names, so that setting moves to this release once it is out; until then older
  copies of LabOps and the workflow still refuse identifying columns.
