# Beets Man v1 lab release

The qualified lab rollout installed and verified Beets Man on Windows and Omarchy. Windows Installer reports version 1.0.1. The approved catalog adapter uses beets 2.14.1.

## Identify the packages

On Windows, launch the qualified per-user MSI, then open **Beets Man** from the Start menu. Verify the MSI SHA-256 against the release receipt before using a copy. The Omarchy source deployment uses the Nuke `DeployOmarchy` target. The release receipt records the exact qualified Omarchy manifest.

## Release verification

The Windows gate passed 5,204 tests, including the separate LAN suite. The rollout checks passed 255 tests with zero failures or skips, including live Direct Sync across Windows and Omarchy. Independent review returned AGREE at 100% accuracy and completeness for both release exit and the overall plan. See the plan closeout for the tested scope and the release receipt for the exact package hashes and retained evidence.

- [Plan closeout](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/plans/PLAN-BEETSMAN-001.migration.md#final-plan-and-lab-release)
- [Release receipt and package hashes](https://github.com/sharpninja/beets-man/blob/codex/beets-plan-hv/docs/plans/evidence/20270101-Beets-Man-Release-Exit.json)
