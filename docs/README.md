# Cubebuilder documentation

Read the guides in [English](src/index.md) or [简体中文](src/zh/index.md). Zensical builds both sets of pages with one configuration.

## Preview a change

Run the commands from this directory with [uv](https://docs.astral.sh/uv/) installed.

```bash
uv run --locked zensical serve
```

Open the local address printed by Zensical. Edit the Markdown files in `src/` and their translations in `src/zh/`. Keep filenames and examples consistent. Use relative links to the corresponding Markdown files. Add new pages to both navigation sections in `zensical.toml`.

## Check the site

```bash
uv run --locked zensical build --clean --strict
```

The build writes to `site/`. The virtual environment, cache and build output stay inside this directory and Git ignores them.

The [Pages workflow](../.github/workflows/docs.yml) checks documentation changes in pull requests. It publishes the contents of `site/` when those changes reach `main`. To republish the current site, run the Documentation workflow on `main` in GitHub Actions.
