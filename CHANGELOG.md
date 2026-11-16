# Changelog

All notable changes to this project are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/).

## [Unreleased]

### Added
- M0 foundations: repository, Apache 2.0 licence, clean-room contribution rules,
  version-1 specification and roadmap.
- Benchmark catalog of 91 scenarios (identify, decode, decode-to-size, encode, process,
  pipeline) with stable ids.
- Corpus generator: 29 files drawn in code from a fixed seed and pinned by SHA-256.
- Shared benchmark harness with `list`, `verify`, `smoke`, `run` and `gate`. The gate
  compares medians on the same machine with a 2 % tolerance.
