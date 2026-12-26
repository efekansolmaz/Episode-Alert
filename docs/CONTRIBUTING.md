# Contributing to EpisodeAlert

Thanks for helping! Please read this guide before opening a pull request.

## Development environment

Prerequisites: .NET SDK 10, Node.js 22+, pnpm 9+, Docker.

```bash
git clone https://github.com/efekansolmaz/Episode-Alert.git && cd Episode-Alert
cp .env.example .env
docker compose up -d postgres
dotnet restore backend/EpisodeAlert.slnx
pnpm install
```

Run the apps as described in [DEPLOYMENT.md](DEPLOYMENT.md#local-development-without-docker-for-apps).

## Branch naming

`feat/<short-description>`, `fix/<…>`, `docs/<…>`, `chore/<…>`, `refactor/<…>`, `test/<…>`.

## Commit conventions

[Conventional Commits](https://www.conventionalcommits.org/): `feat(calendar): add week view`, `fix(auth): rotate refresh token on reuse`. Use the imperative mood; reference issues (`Closes #12`).

## Pull requests

1. Keep PRs focused; describe *why* and include screenshots for UI changes.
2. Update docs (`docs/`) when behaviour, API or configuration changes.
3. All CI checks must pass (build, tests, lint, format).
4. At least one maintainer review is required.

## Testing requirements

* Backend: `dotnet test backend/EpisodeAlert.slnx` — unit, integration (needs Docker for Testcontainers or `EA_TEST_DB` connection string) and architecture tests.
* Frontend: `pnpm --filter @episodealert/web test` (Vitest) and `pnpm --filter @episodealert/web test:e2e` (Playwright, full stack with fixture providers).
* New business logic requires unit tests; new endpoints require integration tests.
* Never hit real provider APIs in default test runs (live tests are opt-in: `Category=LiveProviders`).

## Code style

* C#: `.editorconfig` rules, nullable enabled, warnings as errors in CI. Run `dotnet format backend/EpisodeAlert.slnx`.
* Controllers stay thin; business rules live in Domain/Application.
* TypeScript: strict mode, ESLint + Prettier (`pnpm lint`, `pnpm format`). No hard-coded UI strings — add keys to both `en` and `tr` locale files.
* Keep provider-specific models inside their adapter.

## Third-party content

Code is MIT licensed. Metadata, images and logos from TMDB, TVmaze, AniList and JustWatch remain subject to their own terms. Do not commit provider data dumps or images.

