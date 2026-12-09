# talent-reservoir-backup: nightly encrypted backups and restore (doc 09 §4, ADR 0018). Build context: repo root.
# Same Postgres image as the database (pg_dump/pg_restore match the server), plus age (BSD-3-Clause) and rclone (MIT).
ARG PG_IMAGE=postgres:17.12@sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9
FROM ${PG_IMAGE}
# Pinned base image plus the OS security fixes published since (CI: Trivy).
RUN (for i in 1 2 3 4 5; do apt-get update && break; echo 'apt mirror not ready, retrying'; sleep 20; done) \
 && apt-get upgrade -y --no-install-recommends \
 && apt-get install -y --no-install-recommends age rclone ca-certificates \
 && rm -rf /var/lib/apt/lists/*
# Free software (ADR 0023): the license and third-party notices travel with the image.
LABEL org.opencontainers.image.licenses="AGPL-3.0-or-later" \
      org.opencontainers.image.title="talent-reservoir-backup"
COPY LICENSE THIRD_PARTY_NOTICES.md /licenses/
COPY deploy/backup/ /usr/local/lib/talent-reservoir-backup/
RUN chmod 0555 /usr/local/lib/talent-reservoir-backup/*.sh
# gosu is the Postgres entrypoint's user switcher; this image runs as 10001 with its own entrypoint and never uses it.
RUN rm -f /usr/local/bin/gosu
USER 10001:10001
ENTRYPOINT ["/usr/local/lib/talent-reservoir-backup/entrypoint.sh"]
