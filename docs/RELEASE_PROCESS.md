# Release Process

## Overview

PortPilot publishes Windows and Linux artifacts through the
`.github/workflows/publish.yml` GitHub Actions workflow. A pushed Git tag whose
name starts with `v` runs the automated test suite and release workflow. A manually
dispatched workflow runs the automated tests and builds the artifacts, but does not
create a GitHub Release.

Release notes are stored in `.github/release-notes/`. Keep one Markdown file per
release and name it after the Git tag, for example `v1.1.1.md`. The workflow
stops before building when the matching file is missing or empty, or when the tag
does not match the `Version` property in `PortPilot-Project.csproj`.

## Prepare a Release

1. Update the `Version` property in `PortPilot-Project.csproj`.
2. Restore packages, run automated tests (`dotnet test PortPilot-Project.slnx -c Release`), and verify Debug and Release builds.
3. Review all changes since the previous release tag.
4. Create `.github/release-notes/vX.Y.Z.md` using the target tag name.
5. Describe user-visible changes, fixes, maintenance work, and known limitations.
6. Commit the version, implementation, documentation, workflow, and release notes.
7. Review the commit before creating the release tag.

For bilingual release notes, keep the English and Traditional Chinese sections
separate. Use an English-only heading and content for the English section, followed
by a Chinese-only heading and content for the Chinese section. Do not combine both
languages in an individual localized subsection heading.

Codex can prepare the version-specific release notes from the Git diff and commit
history. The workflow does not call an AI service; it publishes the reviewed
Markdown file committed to the repository.

## Publish a Release

After reviewing the release commit, push the branch and its matching tag:

```bash
git push origin master
git tag vX.Y.Z
git push origin vX.Y.Z
```

The tag must match the release-notes filename and should match the project version.
For version `1.1.1`, use tag `v1.1.1` and file
`.github/release-notes/v1.1.1.md`.

The workflow publishes four artifacts:

- Windows x64 standalone
- Windows x64 framework-dependent
- Linux x64 standalone
- Linux x64 framework-dependent

The GitHub Release is created as a draft. Review its body and attached artifacts
on GitHub before publishing it.

## Run a Build Without Releasing

Use **Run workflow** on the GitHub Actions page to run the automated test suite and
validate all publish targets.
Manual runs do not execute the release-notes check and do not create a GitHub
Release because those steps require a tag reference.

## Correct a Failed Release

If **Run Automated Tests** fails, the workflow stops before packaging or uploading
any release archives. Fix the failing test or implementation and run
`dotnet test PortPilot-Project.slnx -c Release`. If release notes are missing,
add the correctly named file.

Commit and push the fix, then use **Run workflow** on the corrected branch to
verify the tests and packaging. A branch run does not upload the archives.
[Re-running the failed job](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/re-run-workflows-and-jobs)
still tests the original commit.

For a release, make sure the tag points to the verified commit. Reuse a version
only after confirming the tag has never been used for a published release.
For an already published release, prepare a new version and matching release notes.
