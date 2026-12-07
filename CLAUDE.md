# Project instructions for Claude

## Git workflow

- Before committing any change, always ask the user whether to create a new branch or commit to an existing one (and which). Do not assume the branch, even if the session or task names a default.

## Docs and website

- With every change, consider whether the docs or website need updating too: `README.md` and `docs/` (`index.html` is the website, including its `FEATURE_DETAILS` pop-up text). Each guide exists as both `.md` and `.html`, so keep the pair in step. If nothing needs changing, no edit is needed.

## Built suite config

- The creator must never store the admin's (build machine's) paths in the built suite config. Files are bundled into the suite's zip, and `SuiteExecutor/Suite.PathResolution.cs` resolves each event's path from that bundled folder at run time. In `SuiteBuilder`, leave path fields such as `FontPath`, `InfPath`, `FilePath`, `RegFilePath`, `ExtPath` and `ScriptPath` unset (or relative), and derive anything needed later (e.g. `FontFileName`, `InfName`) from the real path before dropping it.
