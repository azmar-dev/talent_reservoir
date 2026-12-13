# ADR 0023 — License: GNU AGPL-3.0-or-later

- Status: Accepted
- Date: 2026-12-06

## Context

The owner will publish the product as free, open-source software (2026-12-06). Until now the repository had no license, so legally nobody could use it. The extractor uses PyMuPDF, which is AGPL-3.0 (ADR 0010), and the stack runs Garage (AGPL-3.0) and ClamAV (GPL-2.0) as separate containers. Every other dependency is permissive (MIT, Apache-2.0, BSD, ISC, PostgreSQL, MPL-2.0, OFL-1.1 fonts).

## Decision

1. **The whole repository is under the GNU AGPL v3 or later** (`AGPL-3.0-or-later`).
   - `LICENSE` holds the verbatim FSF text (SHA-256 `0d96a4ff…abcb0`), with a copy in `extractor/` because the extractor image builds from that folder.
   - The SPDX id is set in `Directory.Build.props` (`PackageLicenseExpression`), the npm `package.json` files and `extractor/pyproject.toml`, and is exposed as `ProductInfo.License`.
   - AGPL matches PyMuPDF and Garage, so no part of the product needs a separate license story. It also keeps hosted modified versions open.
2. **Third-party notices are generated, not hand-written.**
   - `tools/third_party_notices.py` reads what actually ships: the NuGet runtime closure of Api and Worker, the web app's production npm packages, and the extractor's non-dev Python packages. It adds a fixed table of the container images and the extractor's Debian packages.
   - It writes `THIRD_PARTY_NOTICES.md` and `extractor/THIRD_PARTY_NOTICES.md`. On every pull request CI runs `--check`, which fails when a listed package's license changed or a new package has a license outside the permissive list (`PERMISSIVE` in the script); copyleft or unknown licenses need a person. After each merge to `main`, `.github/workflows/refresh-notices.yml` regenerates both files and commits them (2026-12-13: replaces an exact-match check, so dependency updates need no extra commit or approval).
3. **The license travels with each image.**
   - Every image the project builds (api, worker, backup, extractor) copies `LICENSE` and the notices to `/licenses/`, and carries `org.opencontainers.image.licenses="AGPL-3.0-or-later"`.
   - Debian copyright files stay in `/usr/share/doc`, and Debian sources are at sources.debian.org.
   - Images of other projects (Postgres, Meilisearch, Garage, ClamAV) are pulled from their publishers, not redistributed.
4. **Source offer to every user (§13) and the legal notice (§5(d)).**
   - Every page, signed in or not, shows "*Product* is free software with no warranty, under the GNU AGPL-3.0 · Source code".
   - The link comes from `GET /api/system/info` (`license`, `sourceUrl`). `TALENT_RESERVOIR_SOURCE_URL` sets it and defaults to `ProductInfo.DefaultSourceUrl`, the project's home.
   - A modified deployment must point it at its own source. The README and `deploy/.env.example` say so.
   - This product-level address is part of the product's identity, like `ProductInfo.Name`. It is not an organization setting (rule 15).
5. **Trademarks.** Provider names are used only to say what the software connects to. No provider logos are shipped. The README states that there is no affiliation.

## Consequences

- Anyone may use, change and run the product, also commercially. Whoever distributes it, or offers a modified version over a network, must offer its source under the same license.
- Companies whose policy forbids AGPL software cannot adopt it as is. A permissive license would need PyMuPDF replaced (pypdfium2, see ADR 0010) and the owner's agreement to relicense.
- Accepting outside contributions under the same license needs no extra paperwork. If the owner wants to keep the right to relicense later, contributors would have to sign a CLA. That is not decided.
