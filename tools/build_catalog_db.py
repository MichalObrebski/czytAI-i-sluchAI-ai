"""Builds the local track catalog (SQLite) from the "Spotify Tracks Dataset" CSV.

The CSV has one row per (track, genre) pair, so a track listed under several genres
appears several times; those rows differ only in genre and, occasionally, popularity.
The database stores each track once, keeps its highest popularity, and moves genres and
artists into their own tables linked to tracks.

Usage:
    python tools/build_catalog_db.py <spotify_songs.csv> [output.db]

The default output is src/czytAI-i-sluchAI-ai/Data/spotify_catalog.db, the file the app
reads (see LocalTrackCatalog.DefaultDatabasePath).
"""

import csv
import os
import sqlite3
import sys

DEFAULT_OUTPUT = os.path.join(
    os.path.dirname(os.path.abspath(__file__)),
    "..", "src", "czytAI-i-sluchAI-ai", "Data", "spotify_catalog.db")

SCHEMA = """
CREATE TABLE tracks (
    id               INTEGER PRIMARY KEY,   -- internal key; keeps the link tables small
    track_id         TEXT    NOT NULL UNIQUE, -- Spotify track id (base62, without the spotify:track: prefix)
    name             TEXT    NOT NULL,
    album            TEXT    NOT NULL,
    popularity       INTEGER NOT NULL,      -- 0-100
    explicit         INTEGER NOT NULL,      -- 0 or 1
    duration_ms      INTEGER NOT NULL,
    danceability     REAL    NOT NULL,      -- 0-1
    energy           REAL    NOT NULL,      -- 0-1
    musical_key      INTEGER NOT NULL,      -- pitch class, 0 = C ... 11 = B
    loudness         REAL    NOT NULL,      -- dB, typically -60 to 0
    mode             INTEGER NOT NULL,      -- 1 = major, 0 = minor
    speechiness      REAL    NOT NULL,      -- 0-1
    acousticness     REAL    NOT NULL,      -- 0-1
    instrumentalness REAL    NOT NULL,      -- 0-1
    liveness         REAL    NOT NULL,      -- 0-1
    valence          REAL    NOT NULL,      -- 0 = sad ... 1 = happy
    tempo            REAL    NOT NULL,      -- BPM; 0 means unknown
    time_signature   INTEGER NOT NULL,      -- beats per bar; 0 means unknown
    -- Name, album, artists and genres in lower case, one per line: the text keyword search
    -- scans, so a search needs no joins or case conversion per row.
    search_text      TEXT    NOT NULL
);

CREATE TABLE genres (
    id   INTEGER PRIMARY KEY,
    name TEXT    NOT NULL UNIQUE COLLATE NOCASE
);

CREATE TABLE track_genres (
    track_id INTEGER NOT NULL REFERENCES tracks (id),
    genre_id INTEGER NOT NULL REFERENCES genres (id),
    PRIMARY KEY (track_id, genre_id)
) WITHOUT ROWID;

-- The dataset has no artist ids, so an artist is identified by its name.
CREATE TABLE artists (
    id   INTEGER PRIMARY KEY,
    name TEXT    NOT NULL UNIQUE
);

-- position 0 is the main artist; the rest follow in the order they are credited.
CREATE TABLE track_artists (
    track_id  INTEGER NOT NULL REFERENCES tracks (id),
    position  INTEGER NOT NULL,
    artist_id INTEGER NOT NULL REFERENCES artists (id),
    PRIMARY KEY (track_id, position)
) WITHOUT ROWID;

-- Popularity floor in searches.
CREATE INDEX ix_tracks_popularity ON tracks (popularity);
-- Genre filter: genre -> its tracks (the primary key covers track -> its genres).
CREATE INDEX ix_track_genres_genre ON track_genres (genre_id, track_id);
-- Artist -> its tracks (the primary key covers track -> its artists).
CREATE INDEX ix_track_artists_artist ON track_artists (artist_id);
"""


def read_tracks(csv_path):
    """Returns (tracks by id, genres by track id, artist names by track id)."""
    tracks = {}
    genres = {}
    artists = {}

    with open(csv_path, encoding="utf-8", newline="") as f:
        for row in csv.DictReader(f):
            track_id = row["track_id"].strip()
            name = row["track_name"].strip()
            if not track_id or not name:
                continue

            genre = row["track_genre"].strip()
            popularity = int(row["popularity"])

            if track_id in tracks:
                tracks[track_id]["popularity"] = max(tracks[track_id]["popularity"], popularity)
                if genre:
                    genres[track_id].add(genre)
                continue

            tracks[track_id] = {
                "track_id": track_id,
                "name": name,
                "album": row["album_name"].strip(),
                "popularity": popularity,
                "explicit": 1 if row["explicit"].strip().lower() == "true" else 0,
                "duration_ms": int(row["duration_ms"]),
                "danceability": float(row["danceability"]),
                "energy": float(row["energy"]),
                "musical_key": int(row["key"]),
                "loudness": float(row["loudness"]),
                "mode": int(row["mode"]),
                "speechiness": float(row["speechiness"]),
                "acousticness": float(row["acousticness"]),
                "instrumentalness": float(row["instrumentalness"]),
                "liveness": float(row["liveness"]),
                "valence": float(row["valence"]),
                "tempo": float(row["tempo"]),
                "time_signature": int(row["time_signature"]),
            }
            genres[track_id] = {genre} if genre else set()
            # Artists are separated by ";" in the CSV.
            artists[track_id] = [a.strip() for a in row["artists"].split(";") if a.strip()]

    return tracks, genres, artists


def build(csv_path, db_path):
    tracks, genres, artists = read_tracks(csv_path)
    for track_id, track in tracks.items():
        lines = [track["name"], track["album"], *artists[track_id], *sorted(genres[track_id])]
        track["search_text"] = "\n".join(lines).lower()

    if os.path.exists(db_path):
        os.remove(db_path)
    os.makedirs(os.path.dirname(os.path.abspath(db_path)), exist_ok=True)

    db = sqlite3.connect(db_path)
    with db:
        db.executescript(SCHEMA)

        columns = list(next(iter(tracks.values())).keys())
        insert_track = f"INSERT INTO tracks ({', '.join(columns)}) VALUES ({', '.join('?' * len(columns))})"
        row_ids = {}
        for track_id, track in tracks.items():
            row_ids[track_id] = db.execute(insert_track, [track[c] for c in columns]).lastrowid

        genre_ids = {}
        for track_id, names in genres.items():
            for name in names:
                key = name.lower()  # genres.name is case-insensitive
                if key not in genre_ids:
                    genre_ids[key] = db.execute("INSERT INTO genres (name) VALUES (?)", (name,)).lastrowid
                db.execute("INSERT INTO track_genres VALUES (?, ?)", (row_ids[track_id], genre_ids[key]))

        artist_ids = {}
        for track_id, names in artists.items():
            for position, name in enumerate(names):
                if name not in artist_ids:
                    artist_ids[name] = db.execute("INSERT INTO artists (name) VALUES (?)", (name,)).lastrowid
                db.execute("INSERT INTO track_artists VALUES (?, ?, ?)", (row_ids[track_id], position, artist_ids[name]))

    # Statistics let the query planner pick the right index for each filter.
    db.execute("ANALYZE")
    db.execute("VACUUM")
    db.close()

    print(f"{db_path}: {len(tracks)} tracks, {len(genre_ids)} genres, {len(artist_ids)} artists")


if __name__ == "__main__":
    if len(sys.argv) not in (2, 3):
        sys.exit(__doc__)
    build(sys.argv[1], sys.argv[2] if len(sys.argv) == 3 else DEFAULT_OUTPUT)
