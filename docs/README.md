# Cubebuilder documentation

Read the guides in [English](src/index.md) or [简体中文](src/zh/index.md). Zensical builds the English site (`zensical.toml` → `site/`) and the Simplified Chinese site (`zensical.zh.toml` → `site/zh/`) as separate localized sites wired together with the header language switcher.

## Preview a change

Run the commands from this directory with [uv](https://docs.astral.sh/uv/) installed.

```bash
# Preview the English site
uv run --locked zensical serve -f zensical.toml

# Preview the Simplified Chinese site
uv run --locked zensical serve -f zensical.zh.toml
```

To preview both languages together with working cross-language links, build both sites and serve `site/`:

```bash
uv run --locked zensical build -f zensical.toml --clean --strict
uv run --locked zensical build -f zensical.zh.toml --clean --strict
python3 -m http.server --directory site 8000
```

Edit the Markdown files in `src/` and their translations in `src/zh/`. Keep filenames and examples consistent, and add new pages to both `zensical.toml` and `zensical.zh.toml`.

## Check the site

```bash
uv run --locked zensical build -f zensical.toml --clean --strict
uv run --locked zensical build -f zensical.zh.toml --clean --strict
```

Build the English site first (`site/`) and the Chinese site second (`site/zh/`). The virtual environment, cache and build output stay inside this directory and Git ignores them.

The [Pages workflow](../.github/workflows/docs.yml) checks documentation changes in pull requests. It publishes the contents of `site/` when those changes reach `main`. To republish the current site, run the Documentation workflow on `main` in GitHub Actions.
