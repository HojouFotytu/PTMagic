# PTMagic development

Follow [CONTRIBUTING](CONTRIBUTING.md) and the [build and regression instructions](_Development/README.md). Keep user settings, credentials, runtime files and downstream project details out of this repository.

## Feature handoff

Every user-visible feature, changed behavior or removal needs an updated [3.0 changelog](CHANGELOG-3.0.md) in the same change. Include Monitor, settings, defaults, validation, diagnostics and compatibility. Update the [architecture reference](_Development/ARCHITECTURE.md) and examples where relevant. Test the behavior and reconcile the changelog mirror.

The shared GPT and Claude worker guide (`exchange/PTM-FEATURES.md`) covers changes that affect settings design, review, validation, delivery or replay. Keep Monitor-only changes in the application changelog. A new build number or a changelog edit alone requires no guide update. For a mixed release, carry only the settings impact into the guide.

For changes in scope, including direct commits and unnumbered features, update the affected sections and name them in the revision summary. Verify examples against the implementation and record the source revision, required build, tests, upgrade limits and replay status. Confirm the guide on its own main branch. Keep project-specific links and operational evidence on that side.

Report the source and guide revisions separately for those changes. If the shared project is inaccessible, identify the outstanding handoff. A successful build alone cannot establish deployment.
