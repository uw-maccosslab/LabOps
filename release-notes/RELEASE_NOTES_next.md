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

## Bug Fixes

## Performance

## Breaking Changes

- **The pre-commit check of LabOps-Projects kept only what keeps the repository usable.** It
  refused a record or `wiki.yaml` that did not parse, a file from `inbox/`, a link under
  `projects/`, and any file over 25 MB (GitHub refuses files over 100 MB, and every clone carries
  every version). LabOps-Projects' `check` workflow builds `labops` from the release its
  `min_app_version` names, so that setting moves to this release once it is out; until then older
  copies of LabOps and the workflow still refuse identifying columns.
