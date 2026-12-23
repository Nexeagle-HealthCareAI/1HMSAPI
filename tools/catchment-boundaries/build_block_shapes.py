#!/usr/bin/env python3
"""Build block outlines for the catchment map from government sources.

Inputs (both downloaded by someone at NexEagle):
  1. Survey of India village boundaries, one file per state (Online Maps Portal,
     Administrative Boundary Database > Village Boundary Database). Shapefile (.shp or a .zip
     of one), GeoJSON or GeoPackage. Downloading needs a signed-in portal account that accepts
     the Survey of India's terms; the map credits "Survey of India".
  2. The Local Government Directory's village list with block codes (lgdirectory.gov.in,
     "All Development Block of India with Covered Villages", or the village directory CSV or
     .zip). Government Open Data Licence India.

The script finds which field of the village file holds a code that matches the LGD list (the
LGD village code or the 2011 census village code), merges the villages of each block into one
outline, simplifies it and writes one GeoJSON file the API carries:

  EasyHMSAPI.Application/Resources/block-shapes.geojson.gz

Each feature: code (LGD block code), name, district, state, lat and lng (official centre, a
point inside the block). A report lists villages that could not be matched.

Ready-made block outlines can be used instead (--blocks): for example the LGD block layer that
the indian_admin_boundaries project republishes from the government's Bharatmaps service
(LGD_Blocks.geojsonl, which carries a block_lgd code on each block). Names then come from the
API's own LGD block list, so the map and the patient records spell blocks the same way.

  python build_block_shapes.py --blocks LGD_Blocks.geojsonl --states 10 19 18 \\
      --out ../../EasyHMSAPI.Application/Resources/block-shapes.geojson.gz

Usage:
  pip install geopandas pyogrio shapely
  python build_block_shapes.py --villages bihar.zip west_bengal.zip assam.zip \\
      --lgd village-directory.csv.zip --out ../../EasyHMSAPI.Application/Resources/block-shapes.geojson.gz
"""
from __future__ import annotations

import argparse
import csv
import gzip
import io
import json
import re
import sys
import zipfile
from pathlib import Path

import geopandas as gpd
import pandas as pd

# Field names the Survey of India and other village layers have used for a village code.
CODE_FIELD_HINTS = re.compile(r"(lgd|vil|village|cen|census|code|vcode|v_code|pc11|ccode)", re.I)
MIN_MATCH_RATE = 0.6


def read_lgd(path: Path) -> pd.DataFrame:
    """The LGD village list: village code, census code, block code and names, as strings."""
    if path.suffix.lower() == ".zip":
        with zipfile.ZipFile(path) as z:
            name = next(n for n in z.namelist() if n.lower().endswith(".csv") and not n.startswith("__MACOSX"))
            raw = z.read(name)
    else:
        raw = path.read_bytes()
    df = pd.read_csv(io.BytesIO(raw), dtype=str, encoding="utf-8-sig").fillna("")
    cols = {c.lower().strip(): c for c in df.columns}

    def col(*needles: str) -> str:
        for key, original in cols.items():
            if all(n in key for n in needles):
                return original
        raise SystemExit(f"LGD file has no column like {' '.join(needles)!r}; columns are {list(df.columns)}")

    out = pd.DataFrame({
        "village": df[col("village", "code")].str.strip(),
        "census": df[col("cunsec")] if any("cunsec" in k for k in cols) else df[col("village", "census")],
        "block_code": df[col("block", "code")].str.strip(),
        "block": df[col("block", "name")].str.strip(),
        "district": df[col("district", "name")].str.strip(),
        "state": df[col("state", "name")].str.strip(),
        "state_code": df[col("state", "code")].str.strip(),
    })
    out["census"] = out["census"].str.strip()
    return out[out["block_code"] != ""]


def read_villages(paths: list[Path]) -> gpd.GeoDataFrame:
    frames = []
    for p in paths:
        src = f"zip://{p}" if p.suffix.lower() == ".zip" else str(p)
        g = gpd.read_file(src)
        if g.crs is None:
            print(f"  {p.name}: no coordinate system given; assuming WGS 84", file=sys.stderr)
            g = g.set_crs(4326)
        frames.append(g.to_crs(4326))
        print(f"  {p.name}: {len(g)} villages, fields {list(g.columns)}", file=sys.stderr)
    return gpd.GeoDataFrame(pd.concat(frames, ignore_index=True), crs=4326)


def norm_code(series: pd.Series) -> pd.Series:
    """Codes as plain digit strings: 0123 and 123.0 both become 123."""
    s = series.astype(str).str.strip().str.replace(r"\.0+$", "", regex=True)
    return s.str.replace(r"^0+(?=\d)", "", regex=True)


def find_join(villages: gpd.GeoDataFrame, lgd: pd.DataFrame, field: str | None) -> tuple[str, str, float]:
    """The village field and LGD key (village or census) that match best."""
    keys = {k: set(norm_code(lgd[k])) - {""} for k in ("village", "census")}
    candidates = [field] if field else [c for c in villages.columns if c != "geometry" and CODE_FIELD_HINTS.search(c)]
    best = ("", "", 0.0)
    for c in candidates:
        values = norm_code(villages[c])
        for k, known in keys.items():
            rate = values.isin(known).mean()
            if rate > best[2]:
                best = (c, k, rate)
    return best


def build(village_paths: list[Path], lgd_path: Path, out: Path, field: str | None, tolerance: float, report: Path | None) -> dict:
    lgd = read_lgd(lgd_path)
    villages = read_villages(village_paths)
    column, key, rate = find_join(villages, lgd, field)
    print(f"Joining village field {column!r} to the LGD {key} code: {rate:.1%} of villages match", file=sys.stderr)
    if rate < MIN_MATCH_RATE:
        raise SystemExit(f"Only {rate:.1%} of villages matched; pass --field with the village code field. Fields: {list(villages.columns)}")

    lookup = lgd.assign(_k=norm_code(lgd[key])).drop_duplicates("_k").set_index("_k")
    villages["_k"] = norm_code(villages[column])
    joined = villages.join(lookup[["block_code", "block", "district", "state", "state_code"]], on="_k")
    unmatched = joined[joined["block_code"].isna()]
    if report is not None:
        unmatched.drop(columns="geometry").to_csv(report, index=False)
        print(f"{len(unmatched)} villages not matched; listed in {report}", file=sys.stderr)

    matched = joined[joined["block_code"].notna()].copy()
    matched["geometry"] = matched.geometry.buffer(0)  # mend small self-crossings before merging
    blocks = matched.dissolve(by="block_code", aggfunc={"block": "first", "district": "first", "state": "first"})
    blocks["geometry"] = blocks.geometry.simplify(tolerance, preserve_topology=True)
    # The official centre: a point guaranteed inside the block.
    inside = blocks.geometry.representative_point()

    def title(s: str) -> str:
        return " ".join(w.capitalize() for w in str(s).split())

    features = []
    for (code, row), pt in zip(blocks.iterrows(), inside):
        geom = json.loads(gpd.GeoSeries([row.geometry], crs=4326).to_json())["features"][0]["geometry"]
        features.append({
            "type": "Feature",
            "properties": {
                "code": int(code), "name": title(row["block"]), "district": title(row["district"]), "state": title(row["state"]),
                "lat": round(pt.y, 5), "lng": round(pt.x, 5),
            },
            "geometry": round_coords(geom),
        })
    collection = {"type": "FeatureCollection", "attribution": "Boundaries: Survey of India; blocks: Local Government Directory", "features": features}
    out.parent.mkdir(parents=True, exist_ok=True)
    data = json.dumps(collection, separators=(",", ":")).encode()
    with gzip.open(out, "wb") as f:
        f.write(data)
    summary = {"blocks": len(features), "villages": len(villages), "matched": len(matched), "unmatched": len(unmatched),
               "field": column, "key": key, "bytes": out.stat().st_size}
    print(json.dumps(summary), file=sys.stderr)
    return summary


def read_lines(path: Path) -> gpd.GeoDataFrame:
    """A GeoJSON file, or line-delimited GeoJSON (one feature per line)."""
    if path.suffix.lower() in (".geojsonl", ".jsonl", ".ndjson"):
        with open(path, encoding="utf-8") as f:
            features = [json.loads(line) for line in f if line.strip()]
        return gpd.GeoDataFrame.from_features(features, crs=4326)
    g = gpd.read_file(path)
    return g.set_crs(4326) if g.crs is None else g.to_crs(4326)


API_BLOCKS = Path(__file__).resolve().parents[2] / "EasyHMSAPI.Application" / "Resources" / "lgd-blocks.csv.gz"


BHARATMAPS_CREDIT = "Block boundaries: LGD / Bharatmaps (Government of India), via DataMeet indian_admin_boundaries"


def build_from_blocks(path: Path, out: Path, states: list[int] | None, tolerance: float,
                      code_field: str = "block_lgd", names: Path = API_BLOCKS, report: Path | None = None,
                      attribution: str = BHARATMAPS_CREDIT) -> dict:
    """Ready-made block outlines keyed by LGD block code: filter, simplify, name from the API's list."""
    with gzip.open(names, "rt", encoding="utf-8") as f:
        known = {int(r["code"]): r for r in csv.DictReader(f)}
    g = read_lines(path)
    if code_field not in g.columns:
        raise SystemExit(f"No {code_field!r} field; fields are {list(g.columns)}")
    g = g[g[code_field].notna()].copy()
    g["code"] = g[code_field].astype(int)
    if states:
        g = g[g["code"].map(lambda c: c in known and int(known[c]["state_code"]) in states)]
    unknown = g[~g["code"].isin(known)]
    g = g[g["code"].isin(known)].copy()
    g["geometry"] = g.geometry.buffer(0)
    g = g.dissolve(by="code")  # a block drawn in several pieces becomes one
    g["geometry"] = g.geometry.simplify(tolerance, preserve_topology=True)
    inside = g.geometry.representative_point()
    features = []
    for (code, row), pt in zip(g.iterrows(), inside):
        k = known[int(code)]
        geom = json.loads(gpd.GeoSeries([row.geometry], crs=4326).to_json())["features"][0]["geometry"]
        features.append({"type": "Feature",
                         "properties": {"code": int(code), "name": k["block"], "district": k["district"], "state": k["state"],
                                        "lat": round(pt.y, 5), "lng": round(pt.x, 5)},
                         "geometry": round_coords(geom)})
    wanted = [c for c, r in known.items() if not states or int(r["state_code"]) in states]
    missing = sorted(set(wanted) - {f["properties"]["code"] for f in features})
    if report is not None:
        with open(report, "w", newline="", encoding="utf-8") as f:
            w = csv.writer(f)
            w.writerow(["code", "state", "district", "block", "problem"])
            for c in missing:
                w.writerow([c, known[c]["state"], known[c]["district"], known[c]["block"], "no outline"])
            for c in sorted(set(unknown["code"])):
                w.writerow([c, "", "", "", "outline with a code not in the API's block list"])
    collection = {"type": "FeatureCollection", "attribution": attribution, "features": features}
    out.parent.mkdir(parents=True, exist_ok=True)
    with gzip.open(out, "wb") as f:
        f.write(json.dumps(collection, separators=(",", ":")).encode())
    summary = {"blocks": len(features), "wanted": len(wanted), "missing": len(missing), "unknown": int(unknown["code"].nunique()), "bytes": out.stat().st_size}
    print(json.dumps(summary), file=sys.stderr)
    return summary


def round_coords(geom: dict, places: int = 4) -> dict:
    def r(c):
        return [round(c[0], places), round(c[1], places)] if isinstance(c[0], (int, float)) else [r(x) for x in c]
    return {"type": geom["type"], "coordinates": r(geom["coordinates"])}


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    src = ap.add_mutually_exclusive_group(required=True)
    src.add_argument("--villages", nargs="+", type=Path, help="Survey of India village boundary files, one per state")
    src.add_argument("--blocks", type=Path, help="Ready-made block outlines with an LGD block code (GeoJSON or .geojsonl)")
    ap.add_argument("--lgd", type=Path, help="LGD village list with block codes (.csv or .zip); needed with --villages")
    ap.add_argument("--states", nargs="+", type=int, help="LGD state codes to keep with --blocks (10 Bihar, 19 West Bengal, 18 Assam)")
    ap.add_argument("--code-field", default="block_lgd", help="Field holding the LGD block code with --blocks")
    ap.add_argument("--attribution", help="Credit shown on the map; defaults to the source's own")
    ap.add_argument("--out", type=Path, default=Path("../../EasyHMSAPI.Application/Resources/block-shapes.geojson.gz"))
    ap.add_argument("--field", help="Village code field in the boundary files, if it is not found by itself")
    ap.add_argument("--tolerance", type=float, default=0.003, help="Simplification in degrees (0.003 is about 300 m)")
    ap.add_argument("--report", type=Path, default=Path("unmatched.csv"))
    args = ap.parse_args(argv)
    if args.blocks:
        build_from_blocks(args.blocks, args.out, args.states, args.tolerance, args.code_field, report=args.report,
                          attribution=args.attribution or BHARATMAPS_CREDIT)
    else:
        if not args.lgd:
            ap.error("--lgd is needed with --villages")
        build(args.villages, args.lgd, args.out, args.field, args.tolerance, args.report)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
