# talent-reservoir-backup: nightly encrypted backups and restore (doc 09 §4, ADR 0018). Build context: repo root.
# Same Postgres image as the database (pg_dump/pg_restore match the server), plus age (BSD-3-Clause) and rclone (MIT).
ARG PG_IMAGE=postgres:17.12@sha256:97fb53376be3e4fb1a8a61421daa69dcc3bf2fa39bda3259f5245f9a455af1a9
FROM ${PG_IMAGE}
RUN apt-get update \
 && apt-get install -y --no-install-recommends age rclone ca-certificates \
 && rm -rf /var/lib/apt/lists/*
COPY deploy/backup/ /usr/local/lib/talent-reservoir-backup/
RUN chmod 0555 /usr/local/lib/talent-reservoir-backup/*.sh
USER 10001:10001
ENTRYPOINT ["/usr/local/lib/talent-reservoir-backup/entrypoint.sh"]
