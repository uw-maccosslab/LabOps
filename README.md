<p align="center">
  <img src="assets/labops-logo.png" alt="LabOps" width="280">
</p>

# LabOps

[![CI](https://github.com/uw-maccosslab/LabOps/actions/workflows/ci.yml/badge.svg)](https://github.com/uw-maccosslab/LabOps/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/uw-maccosslab/LabOps?display_name=tag&label=release)](https://github.com/uw-maccosslab/LabOps/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/uw-maccosslab/LabOps/total?label=downloads&color=success)](https://github.com/uw-maccosslab/LabOps/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4.svg)](https://dotnet.microsoft.com/)
[![Windows](https://img.shields.io/badge/platform-Windows-0078D6.svg)](https://github.com/uw-maccosslab/LabOps/releases/latest)
[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)

A Windows app for the MacCoss Lab. Its **Projects** area tracks the lab's work in
[LabOps-Projects](https://github.com/uw-maccosslab/LabOps-Projects): labs, their projects (one set of
samples each) and the projects' experiments, from samples received to results returned, with
sample metadata, Octopus plate layouts, and links to the data and notebooks on Panorama. Its
**Protocols** area holds the lab's protocols in
[LabOps-Protocols](https://github.com/uw-maccosslab/LabOps-Protocols), each in one format with
every version ever published, and a project's steps record the version they followed. Its
**Quotes** area, for the people who prepare them, works on the Proteomics Services quotes in
[LabOps-Quotes](https://github.com/uw-maccosslab/LabOps-Quotes). Claude Code does the
paperwork in all three, and everything stays in sync with GitHub.

[How LabOps fits together](docs/architecture.md) explains, with figures, how the app works
with the repositories, their engines, Claude Code, GitHub and Panorama.

## Installing

Download `MacCossLab.LabOps-stable-Setup.exe` from the latest
[release](https://github.com/uw-maccosslab/LabOps/releases) and run it. No
administrator rights are needed. The first time it starts, Setup walks through:

1. Installing Git (with Windows' own installer, winget).
2. Signing in to GitHub in your browser, with your lab account.
3. Installing Claude Code and signing in with your lab Claude account.
4. Downloading the lab projects to a folder you choose, or using a copy you already have, then
   the lab protocols, and the quotes too if your account has access to them.
5. Preparing the engines (downloads Python once; nothing to install yourself).
6. Putting the name from your GitHub account on the changes you save.

**Setup** (top right) opens the same list later. A step that is done keeps a button to do it
again:

- **GitHub sign-in: Use a different account.** On a computer where GitHub was already signed in
  before LabOps was installed, Setup takes that account as done, even when it is someone else's.
  This signs in with yours in the browser (if GitHub shows the wrong account there, sign out of
  GitHub in the browser first). Then click **Use my GitHub name** on Git identity, so the changes
  you save carry your name rather than the other account's. When a `GH_TOKEN` or `GITHUB_TOKEN`
  environment variable is set, it picks the account over any sign-in; the step names the variable
  to remove instead.
- **Claude sign-in: Sign in again**, for a Claude session that has expired.

The app updates itself: when a new version is ready it shows "Update ready: restart to install".

### Coming from ChargeState

LabOps was called ChargeState until 26.7.0, and ChargeState does not update to it: install LabOps
once as above. The first time it starts it takes over ChargeState's settings (your copies of the
lab projects and quotes, and Claude conversations to resume) and its Panorama sign-in, so Setup has
nothing to ask. It then offers to open Windows' Installed apps, where you uninstall ChargeState.

## Accounts and access

What each person needs before Setup, and who gives it:

| Account or access | Who needs it | How they get it |
|---|---|---|
| A GitHub account in the [uw-maccosslab](https://github.com/uw-maccosslab) organization | Everyone | An organization owner invites them under the organization's People. Setup signs in to GitHub in the browser. |
| [LabOps](https://github.com/uw-maccosslab/LabOps): read | Everyone | Nothing to do: the repository is public. The app downloads its updates from there. |
| [LabOps-Projects](https://github.com/uw-maccosslab/LabOps-Projects): **write** | Everyone who records progress | The repository is internal, so every member can read it, but saving anything (a step, a link, a wiki page's text, Claude's work) pushes to it, which needs Write. An owner gives it on the repository's Settings > Collaborators and teams, best through a team (for example "lab", with Write). With Read only, LabOps shows the projects and refuses to save. |
| [LabOps-Protocols](https://github.com/uw-maccosslab/LabOps-Protocols): **write** | Everyone who writes, changes or publishes protocols | The repository is internal, so every member can read every protocol and version. Writing, publishing and retiring push to it, which needs Write, given the same way as for the projects (a "lab" team with Write). |
| [LabOps-Quotes](https://github.com/uw-maccosslab/LabOps-Quotes): **write** | Only the people who prepare quotes | The repository is private. An owner gives each of them Write on its Settings > Collaborators and teams. Its `config/app.yaml` lists who sees the Send button. |
| A Claude account in the lab's Claude organization | Everyone who uses Claude in the app | An admin of the lab's Claude organization adds them. Setup installs Claude Code and signs in. Tracking steps, links, View samples and the wiki page work without it; Claude's buttons do not. |
| A [Panorama](https://panoramaweb.org) account | Everyone who browses Panorama from the app or publishes a wiki page | A panoramaweb.org account with access to the lab's folders in the MacCoss project. Browsing needs Reader in those folders; publishing a project's wiki page needs Editor (or higher) in the project's folder. A Panorama admin of the MacCoss project grants these. |

The organization's base permission is **Read** today, which gives every member read access to
every repository, including the private LabOps-Quotes (prices included). To keep the quotes to
the people who prepare them, an owner sets the base permission to **No permission** (Organization
settings > Member privileges) and gives those people Write on LabOps-Quotes; LabOps is
public, and LabOps-Projects and LabOps-Protocols stay readable to every member because they are internal. The
same owner then gives LabOps-Projects and LabOps-Protocols Write to everyone who records progress or
writes protocols.

### Panorama sign-in

LabOps signs in to Panorama the way PanoramaBridge does, and asks only when it has to:

1. If PanoramaBridge is signed in on the same computer, LabOps uses that sign-in (an API key or a
   user name and password), read from Windows Credential Manager. There is nothing to do.
2. Otherwise, the first time you choose Browse or Wiki page, LabOps asks for a Panorama API key
   (recommended) or a user name and password, checks it with Panorama, and keeps it in Windows
   Credential Manager, as `LabOps:https://panoramaweb.org`, for next time. A sign-in saved by
   ChargeState is used too.

To make an API key: sign in at [panoramaweb.org](https://panoramaweb.org), open the menu under
your name (top right) and choose **API Keys** (on some versions, under My Account), then
**Generate API Key**. Copy it right away, since Panorama shows it only once, and paste it into
LabOps' sign-in window (or PanoramaBridge's). The key acts as your account, with your account's
access:

- Keep it only in a sign-in window. Never paste it into a chat with Claude, an email, a message,
  or a file in a repository.
- When it expires, LabOps says Panorama did not accept the sign-in and asks for a new one.
- To remove it from a computer, open Windows Credential Manager > Windows Credentials and remove
  `LabOps:https://panoramaweb.org` (PanoramaBridge's entry, `PanoramaBridge:https://panoramaweb.org`,
  belongs to PanoramaBridge).

Who can read a project's wiki page is set in Panorama, not in LabOps: everyone with access to the
project's folder can read it, so a lab member gives a collaboration's collaborators access to that
folder (the folder's Permissions in Panorama), and only that folder.

## Using it

Projects:

- **New project:** describe the work or paste an email; Claude sets up the lab, the project and
  its experiments. **New experiment** on a project adds another measurement of its samples.
- **Start / Done / Skip** on each step of the samples' or an experiment's timeline, with a date
  and a note. **Assign** gives a step to a person; **Plan** sets when it should start and finish,
  and a step past its plan shows as late; **Add a step** covers anything the timeline does not
  show yet.
- **Batches** splits sample prep or data acquisition into batches, each a step of its own under
  it, started, finished, assigned and planned on its own. Importing an Octopus layout makes one
  sample prep batch per plate.
- Each step has the buttons for its work, and shows what was recorded for it. They work whatever
  the step's status, so a Panorama folder or a notebook can be recorded before the work starts:
  - **Metadata organized:** **Organize with Claude** (choose the collaborator's sample sheet; it
    is kept in the project's `metadata/received/` for the lab, and Claude builds the sample table
    from it) and **View samples** (the table in a grid to sort and search, with the QC rows
    counted, and the files it was made from).
  - **Plate layout:** **Open in Octopus** and **Import layout**, to lay the samples out on plates
    and keep the layout.
  - **Sample prep** (or an experiment's assay development or data acquisition): **Add notebook**,
    the ELN notebook on Panorama, and **Add protocol**, the protocol the work followed at the
    published version used, with **Changes from this version** for anything the work did
    differently (one change per line). The protocol then shows on the step with its changes;
    clicking it opens that version in the Protocols area, and the project's wiki page lists it.
  - **Data deposited to Panorama:** **Add raw data folder**, where PanoramaBridge uploads.
  - **Signal processing:** **Add results folder**, with the Skyline documents.
  - **Browse...** finds folders and notebooks on Panorama, signed in the way PanoramaBridge is. A
    timeline without the step keeps its buttons beside its heading.
- **Wiki page:** the project's page on Panorama, as in the BioTRACK folder: status, every step with
  its dates, who and notes, the samples, and the data with their Skyline documents. Preview it,
  have Claude write its summary, plan and description of the samples, and publish it; after that
  the app republishes it after every change. The collaborators who can open the folder read it.
- The list shows active and on-hold projects; **Show closed** adds the closed ones.
- **Overview** (beside **List**) shows the open work five ways: **Needs attention** (late steps,
  steps due in the next 7 days, records with errors), **Board**, **Timeline**, **Calendar** and
  **Instruments** (each instrument's bookings, with overlaps in red). **Whose** and **Lab** narrow it
  to one person or one lab. When the projects repository names a dashboard folder, **Publish to
  Panorama** puts a summary of every lab's open work there, and LabOps keeps it up to date.

Protocols:

- The list shows every protocol by category, with its current version and when it was published;
  **Show retired** adds the retired ones. **Showing** picks any version ever published, or the
  draft, and shows it as the printable page; **Print** opens it in the browser to print or save
  as a PDF. A method named on the page (a KingFisher program, an instrument method) opens in File
  Explorer when clicked.
- **Used by** counts the projects and experiments that followed each protocol; the selected
  protocol lists each one with its step, the version followed and any changes, so a mistake found
  in a version shows at once whose work used it.
- **New protocol:** give a title and a category, and choose the original if there is one (Word,
  PDF, LaTeX, Markdown or text). Claude writes it in the lab's format, lists every correction and
  question for you to check, and it stays a draft.
- **Ask Claude to change it** and **Update from a file** (a newer original) change the draft; the
  published versions stay as they are. **Show changes** shows what the draft changes since the
  current version.
- **Publish version N** makes the draft the next version, the one to use at the bench, with what
  it changes. A published version never changes. **Retire** marks a protocol as no longer used,
  naming the one that replaces it.

Quotes:

- **New quote:** paste the request email, or give a Gmail search that finds it. Claude drafts
  the quote and shows a summary.
- **Ask Claude to change it:** describe the change in plain words.
- **Send / PO received / Invoiced / Declined / Make a revision:** one button each. Send is shown
  only to the approvers listed in the quotes repository.
- Everything you do is saved to GitHub right away, and other people's work arrives on its own.

In the Claude pane, **Ctrl+V** attaches a screen capture or files copied in File Explorer, as
dropping them there does.

## Developing

See [docs/](docs/README.md) for how the pieces fit together, and [CLAUDE.md](CLAUDE.md) for
working on the code.

## License

LabOps is licensed under the [Apache License, Version 2.0](LICENSE).
