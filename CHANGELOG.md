# Changelog

All notable changes to b-speak. From 0.3.0 on, release-please writes this file from the Conventional Commit titles of merged pull requests (see [CONTRIBUTING.md](CONTRIBUTING.md)).

## [0.3.0](https://github.com/BlakeHastings/b-speak/compare/v0.2.0...v0.3.0) (2026-12-16)


### Features

* add a turn-taking evaluation harness with an AMI meeting corpus baseline, and import recorded sessions into it ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* **cli:** a b-speak theme, readable help and a demo room ([#17](https://github.com/BlakeHastings/b-speak/issues/17)) ([7d9409e](https://github.com/BlakeHastings/b-speak/commit/7d9409e338dc2d3a1e5a71187cddcefe654c239d))
* **cli:** a themed update with release notes, progress and a demo ([#21](https://github.com/BlakeHastings/b-speak/issues/21)) ([10f6000](https://github.com/BlakeHastings/b-speak/commit/10f60004ea1da2f2a9db9ede10d180e056825fce))
* let agents on other machines join a room over the network ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* let Smart Turn decide when an agent may speak after you stop ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* **network:** a configurable discovery port, so smoke passes beside a running network host ([#20](https://github.com/BlakeHastings/b-speak/issues/20)) ([da1721a](https://github.com/BlakeHastings/b-speak/commit/da1721a0e829447ca2b9fb3ed612f5d16b2a0848)), refs [#18](https://github.com/BlakeHastings/b-speak/issues/18)
* record sessions on request and count probable cut-offs live ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* stop the host by itself once the room has been empty for a while ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* treat speech after a short pause as a continuation of the same thought, and hold the floor while the user may not be done ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* update channels (stable and edge), automatic updates while nobody is using b-speak, and releases through release-please with a changelog ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))


### Bug Fixes

* **audio:** a sound too short to be speech no longer stops an agent ([#16](https://github.com/BlakeHastings/b-speak/issues/16)) ([9436d61](https://github.com/BlakeHastings/b-speak/commit/9436d6151108ef049e6a8274d2c1cb1d23871515)), refs [#14](https://github.com/BlakeHastings/b-speak/issues/14)
* count cut-offs hidden behind a filler that speech to text dropped apart from the rest ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))
* forget granted voices once a speech ends, and release Smart Turn when the host stops ([afa66bc](https://github.com/BlakeHastings/b-speak/commit/afa66bc1e2a0a62a82b1929ea602a5fb41929042))

## 0.2.0 and earlier

Releases up to 0.2.0 are described in their [GitHub release notes](https://github.com/BlakeHastings/b-speak/releases).
