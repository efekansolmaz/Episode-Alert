# Security Policy

## Reporting a Vulnerability

Please report security vulnerabilities privately using **GitHub Private Vulnerability Reporting** on this repository:

1. Open the **Security** tab of `efekansolmaz/Episode-Alert`.
2. Select **Advisories** → **Report a vulnerability**.
3. Provide a clear description, affected component/version, reproduction steps, and potential impact.

Please do **not** open a public GitHub issue for suspected security vulnerabilities.

## Supported Versions

Security fixes target the latest state on the `main` branch.

| Version / Branch | Supported |
| --- | --- |
| `main` | Yes |

## Scope

In scope:

- EpisodeAlert API, Worker, Web PWA, shared packages, Docker Compose templates, and deployment scripts in this repository.

Out of scope:

- Third-party provider APIs and services (TMDB, TVmaze, AniList, JustWatch, Web Push vendor endpoints).
- Self-hosted operator infrastructure, secrets, or misconfigurations outside the provided defaults.

## Response Expectations

This is a maintainer-run project. Every valid report will be acknowledged as soon as reasonably possible, triaged, and tracked privately until a fix or mitigation is ready.
