# Changelog

## 1.1.0

- Runs on .NET 8, 9, 10 and later. Version 1.0.0 needed .NET 10
- README: how to let an AI agent run aicheck

## 1.0.0

First release.

- Five checks: public API, authorisation, weaker tests, hidden errors and packages
- Compares uncommitted changes, or a whole branch with `--base`
- Text, JSON and SARIF reports, and `--fail-on` for build pipelines
- Settings in `.aicheck.json`
