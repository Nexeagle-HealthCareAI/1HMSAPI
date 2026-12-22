"""Checks build_block_shapes.py on made-up villages: run with  python test_build_block_shapes.py"""
import gzip
import json
import tempfile
from pathlib import Path

import geopandas as gpd
from shapely.geometry import Point, box

import build_block_shapes as b

LGD_HEADER = ("State code,State Name(In English),State census code,District code,District Name(In English),District census code,"
              "Subdistrict code,Subdistrict Name(In English),Subdistrict census code,Village code,Village Name(In English),"
              "VillageCunsecCode,Localbody Code,Localbody Name(In English),Localbody Census Code,Block code,Block Name(In English)")


def run():
    tmp = Path(tempfile.mkdtemp())
    rows = [
        # village code, census code, block code, block
        ("1001", "0230001", "2007", "PURNIA EAST"),
        ("1002", "0230002", "2007", "PURNIA EAST"),
        ("1003", "0230003", "1998", "BAISI"),
        ("1004", "0230004", "1998", "BAISI"),
    ]
    lines = [LGD_HEADER] + [f"10,BIHAR,10,214,PURNIA,9,1,Purnia,1,{v},Village {v},{c},,,,{bc},{bn}" for v, c, bc, bn in rows]
    (tmp / "lgd.csv").write_text("\n".join(lines))

    # Two side-by-side villages per block; the boundary file uses census codes, as Survey of India layers often do.
    geoms = [box(87.40, 25.70, 87.45, 25.75), box(87.45, 25.70, 87.50, 25.75), box(87.60, 25.90, 87.65, 25.95), box(87.65, 25.90, 87.70, 25.95),
             box(80, 20, 80.01, 20.01)]
    villages = gpd.GeoDataFrame({"OBJECTID": [1, 2, 3, 4, 5], "VIL_CEN_CD": ["230001", "230002", "230003", "230004", "999999"],
                                 "AREA": [1, 2, 3, 4, 5]}, geometry=geoms, crs=4326)
    villages.to_file(tmp / "villages.geojson", driver="GeoJSON")

    out = tmp / "block-shapes.geojson.gz"
    summary = b.build([tmp / "villages.geojson"], tmp / "lgd.csv", out, None, 0.0005, tmp / "unmatched.csv")
    assert summary["field"] == "VIL_CEN_CD" and summary["key"] == "census", summary
    assert summary["blocks"] == 2 and summary["matched"] == 4 and summary["unmatched"] == 1, summary

    data = json.loads(gzip.open(out).read())
    assert data["attribution"].startswith("Boundaries: Survey of India")
    feats = {f["properties"]["code"]: f for f in data["features"]}
    assert set(feats) == {2007, 1998}
    east = feats[2007]
    assert east["properties"]["name"] == "Purnia East" and east["properties"]["district"] == "Purnia"
    # The two villages merged into one outline covering both, with its centre inside it.
    shape = gpd.GeoDataFrame.from_features([east], crs=4326).geometry[0]
    assert abs(shape.area - box(87.40, 25.70, 87.50, 25.75).area) < 1e-6
    assert shape.contains(Point(east["properties"]["lng"], east["properties"]["lat"]))
    assert "999999" in (tmp / "unmatched.csv").read_text()
    print("ok", summary)


def run_blocks():
    """Ready-made outlines: filtered by state, pieces merged, names from the API's LGD list."""
    tmp = Path(tempfile.mkdtemp())
    lines = [
        {"type": "Feature", "properties": {"block_lgd": 2007, "block_name": "PURNIA EAST"}, "geometry": box(87.4, 25.7, 87.5, 25.8).__geo_interface__},
        {"type": "Feature", "properties": {"block_lgd": 2007, "block_name": "PURNIA EAST"}, "geometry": box(87.5, 25.7, 87.55, 25.8).__geo_interface__},
        {"type": "Feature", "properties": {"block_lgd": 7372, "block_name": "KAGAWADA"}, "geometry": box(74.8, 16.7, 74.9, 16.8).__geo_interface__},
        {"type": "Feature", "properties": {"block_lgd": 999999, "block_name": "UNKNOWN"}, "geometry": box(87, 25, 87.1, 25.1).__geo_interface__},
    ]
    src = tmp / "blocks.geojsonl"
    src.write_text("\n".join(json.dumps(l) for l in lines))
    out = tmp / "out.geojson.gz"
    summary = b.build_from_blocks(src, out, [10], 0.0005, report=tmp / "report.csv")
    data = json.loads(gzip.open(out).read())
    codes = [f["properties"]["code"] for f in data["features"]]
    assert codes == [2007], codes
    east = data["features"][0]
    assert east["properties"]["name"] == "Purnia East" and east["properties"]["state"] == "Bihar"
    shape = gpd.GeoDataFrame.from_features([east], crs=4326).geometry[0]
    assert abs(shape.area - box(87.4, 25.7, 87.55, 25.8).area) < 1e-6
    assert data["attribution"] == b.BHARATMAPS_CREDIT
    assert summary["missing"] == summary["wanted"] - 1
    print("ok", summary)


if __name__ == "__main__":
    run()
    run_blocks()
