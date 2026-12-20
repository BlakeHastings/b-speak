# Changelog

All notable changes to b-speak. From 0.3.0 on, release-please writes this file from the Conventional Commit titles of merged pull requests (see [CONTRIBUTING.md](CONTRIBUTING.md)).

## [0.4.0](https://github.com/BlakeHastings/b-speak/compare/v0.3.0...v0.4.0) (2026-12-20)


### Features

* **cli:** a themed setup and selftest that a person can read ([#49](https://github.com/BlakeHastings/b-speak/issues/49)) ([ca394eb](https://github.com/BlakeHastings/b-speak/commit/ca394ebd4897073e3b310119a1d6d551a16c05e2))
* **cli:** readable screens for the commands you run at a terminal ([#50](https://github.com/BlakeHastings/b-speak/issues/50)) ([a50d514](https://github.com/BlakeHastings/b-speak/commit/a50d51416e64e80c5e144d8affe774fe77e8d2be))
* **host:** start a room with host post, in the background by default, and share it on the network while it runs ([#39](https://github.com/BlakeHastings/b-speak/issues/39)) ([d8d16a8](https://github.com/BlakeHastings/b-speak/commit/d8d16a8c841d0db442b75e477b64956370f8a790)), refs [#33](https://github.com/BlakeHastings/b-speak/issues/33)
* **stt:** download the GPU backend, say when it is not in use, and choose models and backend ([#59](https://github.com/BlakeHastings/b-speak/issues/59)) ([c1c59ce](https://github.com/BlakeHastings/b-speak/commit/c1c59ce44f6f9582fb46196d1992aca1a6fbfca1))
* **update:** three channels: edge on every merge, nightly every night, stable when released ([#47](https://github.com/BlakeHastings/b-speak/issues/47)) ([a12f880](https://github.com/BlakeHastings/b-speak/commit/a12f880e03902b3c48ce5eadd699b9ecec2debf1))


### Bug Fixes

* **ci:** run release-please on every push to main again ([#32](https://github.com/BlakeHastings/b-speak/issues/32)) ([ef67fee](https://github.com/BlakeHastings/b-speak/commit/ef67fee92fbe00fe28b5b7801a831586292261f2))
* **cli:** bspeak setup takes the defaults instead of asking ([#61](https://github.com/BlakeHastings/b-speak/issues/61)) ([089c053](https://github.com/BlakeHastings/b-speak/commit/089c053bd17dffaca22733b32741a91871dd99b6))
* **cli:** check argument values before starting the host ([#54](https://github.com/BlakeHastings/b-speak/issues/54)) ([baedb3d](https://github.com/BlakeHastings/b-speak/commit/baedb3de88ea0a99324d09610ca894c1a1b66450)), refs [#52](https://github.com/BlakeHastings/b-speak/issues/52)
* **cli:** refuse an unknown command before starting the host ([#43](https://github.com/BlakeHastings/b-speak/issues/43)) ([6eccbd1](https://github.com/BlakeHastings/b-speak/commit/6eccbd1eb91c62fcddbeac6dbf99cad1f4ae54d5))


### Performance

* **build:** ship only the target platform's native files and the espeak-ng dictionaries Kokoro uses ([#51](https://github.com/BlakeHastings/b-speak/issues/51)) ([d3a7652](https://github.com/BlakeHastings/b-speak/commit/d3a7652f266cb54b109f2860c8922d5c76e1c3b1))
* **build:** trim release builds, with JSON that needs no reflection ([#55](https://github.com/BlakeHastings/b-speak/issues/55)) ([1e5aa91](https://github.com/BlakeHastings/b-speak/commit/1e5aa9107e8151e7be0e50b80097d60fecb008b6))
* **turns:** get your words to agents sooner after you stop talking ([#57](https://github.com/BlakeHastings/b-speak/issues/57)) ([14bb01f](https://github.com/BlakeHastings/b-speak/commit/14bb01ff734993b4b75bad94dd1de092503658b4))


### Documentation

* prepare the repository for open source contributions ([#30](https://github.com/BlakeHastings/b-speak/issues/30)) ([49e8b59](https://github.com/BlakeHastings/b-speak/commit/49e8b596309672c62b184b075fc65eb1b29f54a4))
* warn that a commit override block's markers belong only on its own first and last lines ([#26](https://github.com/BlakeHastings/b-speak/issues/26)) ([c5bd96e](https://github.com/BlakeHastings/b-speak/commit/c5bd96e931e60f81d245468037306f6961a0b7e3))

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
