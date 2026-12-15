"""Reset an Alo SQLite database after the service has been stopped.

The private SQLite backup retains users, spaces, chats and attachments.
Run as the server administrator with explicit database and backup paths.
"""

import argparse
from contextlib import closing
import os
from pathlib import Path
import sqlite3


TABLES = (
    "direct_read", "direct_likes", "direct_meta", "direct_files", "direct",
    "replies", "reactions", "attachments", "messages", "rooms", "members", "spaces",
    "friends", "profiles", "bios", "sessions", "accounts", "recent_registrations", "users",
)


def reset(database, backup):
    database = database.resolve(strict=True)
    if not database.is_file() or backup.resolve() == database:
        raise ValueError("Expected distinct database and backup files")
    if backup.exists() or backup.is_symlink():
        raise FileExistsError(backup)
    if not backup.parent.is_dir():
        raise ValueError("Create the private backup directory first")
    with closing(sqlite3.connect(database.as_uri() + "?mode=rw", uri=True, timeout=5)) as writer:
        writer.execute("BEGIN IMMEDIATE")
        known = {row[0] for row in writer.execute(
            "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'")}
        if known != set(TABLES):
            raise RuntimeError("Unexpected Alo schema. No data removed.")
        users = writer.execute("SELECT COUNT(*) FROM users").fetchone()[0]
        with os.fdopen(os.open(backup, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "wb"):
            pass
        with closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True)) as reader:
            with closing(sqlite3.connect(backup)) as target:
                reader.backup(target)
                integrity = target.execute("PRAGMA quick_check").fetchone()
                count = target.execute("SELECT COUNT(*) FROM users").fetchone()
                if integrity != ("ok",) or count != (users,):
                    raise RuntimeError("Backup failed verification. No data removed.")
        with backup.open("rb+") as saved:
            os.fsync(saved.fileno())
        writer.execute("PRAGMA secure_delete=ON")
        for table in TABLES:
            writer.execute(f'DELETE FROM "{table}"')
            if writer.execute(f'SELECT 1 FROM "{table}" LIMIT 1').fetchone():
                raise RuntimeError(f"Reset incomplete for {table}")
        writer.commit()
        writer.execute("PRAGMA wal_checkpoint(TRUNCATE)").fetchall()
    print(f"Removed Alo accounts: {users}; verified backup: {backup}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database", type=Path)
    parser.add_argument("backup", type=Path)
    parser.add_argument("--reset-all-linked-data", action="store_true", required=True)
    options = parser.parse_args()
    reset(options.database, options.backup)
