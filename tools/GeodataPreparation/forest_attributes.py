"""Optional source-reported leaf type; no density or spacing inference."""

import sqlite3
from collections.abc import Mapping


def create_forest_attributes(connection: sqlite3.Connection) -> None:
    connection.execute(
        "CREATE TABLE forest_attributes(feature_id INTEGER PRIMARY KEY "
        "REFERENCES features(id),leaf_type INTEGER NOT NULL CHECK(leaf_type IN (1,2,3)))"
    )


def add_forest_attributes(
    connection: sqlite3.Connection,
    feature_id: int,
    kind: str,
    tags: Mapping[str, str],
) -> None:
    if kind != "Forest":
        return
    leaf_type = {"broadleaved": 1, "needleleaved": 2, "mixed": 3}.get(
        tags.get("leaf_type", "")
    )
    if leaf_type is not None:
        connection.execute(
            "INSERT INTO forest_attributes VALUES(?,?)", (feature_id, leaf_type)
        )
