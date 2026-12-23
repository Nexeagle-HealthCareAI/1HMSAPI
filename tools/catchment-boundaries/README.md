# Block outlines for the catchment map

The Admin Dashboard's "Where patients come from" map shades each block by its number of patients once the API has official block outlines. Until then it shows a bubble at each block's centre, and everything else works the same.

The outlines shipped in `EasyHMSAPI.Application/Resources/block-shapes.geojson.gz` cover Bihar, West Bengal and Assam: 1,106 of the 1,120 blocks in the API's LGD list, every Bihar block included. The 14 without an outline (8 in Assam, 6 in West Bengal) are listed by the script's report; patients there are placed as in phase 1.

## The way they were built: ready-made LGD block outlines

The government's Bharatmaps service (mapservice.gov.in, run by NIC) publishes the LGD block layer, each block carrying its LGD code. The DataMeet-linked project [indian_admin_boundaries](https://github.com/ramSeraph/indian_admin_boundaries) republishes it as `LGD_Blocks.geojsonl.7z` in its `blocks` release, under CC0 with a request to credit DataMeet and the government source. The map shows "Block boundaries: LGD / Bharatmaps (Government of India), via DataMeet indian_admin_boundaries".

```
pip install geopandas pyogrio shapely py7zr
# download LGD_Blocks.geojsonl.7z from the release and unpack it outside the repository, then:
python build_block_shapes.py --blocks LGD_Blocks.geojsonl --states 10 19 18 \
  --out ../../EasyHMSAPI.Application/Resources/block-shapes.geojson.gz --report unmatched.csv
```

`--states` takes LGD state codes (10 Bihar, 19 West Bengal, 18 Assam); add more as hospitals open elsewhere. Names come from the API's LGD list, so the map spells blocks the way patient records do. The same release has PMGSY block outlines published under the Government Open Data Licence India, a fallback if the Bharatmaps layer is ever withdrawn.

## The other way: Survey of India villages grouped by block

No government source publishes block outlines from the Survey of India itself. The Survey of India publishes village boundaries, and the LGD says which block each village belongs to. `build_block_shapes.py --villages` joins the two and merges the villages of each block into one outline. The portal needs a completed registration (profile, organisation details, an ID document and its terms), so this route is kept for later.

### 1. Download the village boundaries (Survey of India)

1. Sign in at the Survey of India Online Maps Portal (onlinemaps.surveyofindia.gov.in) with a NexEagle account, and accept the portal's terms. This step has to be done by a person.
2. Open the Administrative Boundary Database and download the village boundaries for each state the hospitals serve. Start with Bihar, West Bengal and Assam.
3. Keep the files outside the repository, for example in `~/catchment-data/soi/`.

Terms: the data falls under the Geospatial Data Guidelines 2021 and the National Geospatial Policy 2022, which allow its use in an Indian product. The map must then credit the Survey of India: pass `--attribution "Boundaries: Survey of India; blocks: Local Government Directory"`.

### 2. Download the village list with block codes (LGD)

From lgdirectory.gov.in, download the report of development blocks with their covered villages, or the full village directory, as CSV. It is published under the Government Open Data Licence India. The block names the API already carries (`EasyHMSAPI.Application/Resources/lgd-blocks.csv.gz`) come from the March 2022 dump; refresh that file from the same report when you refresh the outlines, so new blocks match.

### 3. Build the outlines

```
pip install geopandas pyogrio shapely
cd tools/catchment-boundaries
python build_block_shapes.py \
  --villages ~/catchment-data/soi/bihar.zip ~/catchment-data/soi/west_bengal.zip ~/catchment-data/soi/assam.zip \
  --lgd ~/catchment-data/lgd/village-directory.csv.zip \
  --out ../../EasyHMSAPI.Application/Resources/block-shapes.geojson.gz
```

The script finds which field of the village files matches the LGD village code or the 2011 census code, and stops if fewer than 60% of villages match; then pass `--field` with the right field name. Villages it could not match are listed in `unmatched-villages.csv`; a few per cent is normal (forest areas, towns, villages added since the dump).

`--tolerance` sets how much the outlines are simplified (0.003 degrees, about 300 m, by default), and coordinates keep 4 decimals (about 11 m). The three states come to about 360 KB compressed; a hospital in Purnia receives about 580 KB of outlines, cached for an hour.

## Shipping new outlines

Commit `block-shapes.geojson.gz` and deploy the API. The project file embeds it only when it exists, so builds without it still work. The file's `attribution` is the credit the map shows. After the deploy, the catchment page fetches the outlines within 200 km of each hospital from `GET hospitals/analytics/catchment/shapes`.

Check the script on made-up villages with `python test_build_block_shapes.py`.
