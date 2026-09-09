# Changelog

## 2.19.3

- Corrected the update checker to query the `Gorillix/AutoChallengeSwap` GitHub Releases API and link to that repository's latest release.

## 2.19.2

- Fixed stale mod-managed challenges remaining in the Challenge Tracker after activity changes.
- Added ladder-aware Auto Bank and Auto Sell Gold tracking for the SoulBinding activity tree.
- Added independent Auto Bank and Auto Sell tracking toggles, separate from passive SoulBinding XP.
- Reworked primary, secondary, and passive challenge priorities so activity switches clear the previous primary bundle without displacing Bury, Auto Bank, Auto Sell, or passive fills unnecessarily.
- Switched tracker throttling, ETA sampling, idle delays, and stale cleanup to real-time seconds instead of game time.
- Improved Bury target replacement so old mod-managed Bury challenges are dropped immediately when the target changes.
- Reorganized ConfigurationManager settings with backward-compatible migration, time sliders, and advanced-rule visibility.
- Added a short handoff guard and verbose diagnostics to prevent delayed combat callbacks from immediately restoring old combat challenges.