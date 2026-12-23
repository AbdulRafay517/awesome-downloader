# Contributing

By taking part you agree to follow the [Code of Conduct](CODE_OF_CONDUCT.md).

Issues and pull requests are welcome. This is an early Windows preview, not a
finished replacement for every commercial downloader feature.

Read the [contributor start guide](docs/CONTRIBUTOR-START-HERE.md) before choosing
work. It explains our roadmap, labels and implementation order. For new feature
work, pick an approved issue and agree your approach and ownership with the
maintainer before coding. Propose features outside the backlog for approval first.

## Development

Fork this repository, create a branch from `main` for one focused change, and set up
your environment as described in the [development guide](docs/development.md). Before
you open a pull request, run:

```powershell
npm test
dotnet test app/AwesomeDownloader.slnx
dotnet build app/AwesomeDownloader
```

## Pull requests

- Link the implementation issue and its parent goal, and identify prerequisites.
- Use `Closes #...` only for an issue fully completed by the PR; use `Refs #...`
  for partial work and parent goals. Keep each PR focused and wait for prerequisite
  changes to merge and pass validation before merging dependent work.
- Explain the problem, the change, and how you tested it.
- Add a line under `## [Unreleased]` in [CHANGELOG.md](CHANGELOG.md) for any
  user-visible change.
- Start commit messages with a type and optional scope, such as
  `fix(extension): …`, `feat(app): …` or `docs: …`, and explain why in the body.
- Add regressions for parsing, transfers, authentication, and lifecycle changes.
- Preserve the compact Windows layout and keyboard accessibility.
- Distinguish local fixture tests from live-browser verification.
- Keep captured URLs, cookies, tokens, browser profiles, and downloads out of Git.
- Do not include proprietary IDM code, extracted binaries, or DRM bypasses.
- Do not use `pull_request_target` to run untrusted contributor code with secrets.

By contributing, you agree to license your original contributions under the MIT
license. Third-party materials must retain compatible upstream notices.

Please be respectful. Do not post private media or session data in bug reports.
