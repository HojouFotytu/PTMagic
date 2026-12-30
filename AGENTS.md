# PTMagic development

Follow [CONTRIBUTING](CONTRIBUTING.md) and the [build and regression instructions](_Development/README.md). Keep user settings, credentials, runtime files and downstream project details out of this repository.

## Feature handoff

Every user-visible feature, changed behavior or removal needs an updated [3.0 changelog](CHANGELOG-3.0.md) in the same change. Include Monitor, settings, defaults, validation, diagnostics and compatibility. Update the [architecture reference](_Development/ARCHITECTURE.md) and examples where relevant. Test the behavior and reconcile the changelog mirror.

For maintainers working with the shared GPT and Claude worker project, updating its existing `exchange/PTM-FEATURES.md` is part of the same handoff, including direct commits and changes with no request number. After the source commit, update the affected sections, name them in the revision summary, verify examples against the implementation, and record the source revision, required build, tests, upgrade limits and replay status. Update the corresponding recommendation when one exists. Confirm the worker guide on its own main branch. Keep repository-specific links and operational evidence on that side.

Report the source revision and guide revision separately. If the shared project is inaccessible, identify the outstanding documentation handoff explicitly. Do not imply deployment from a successful build.
