"""Recreate the embedded weather map data from the pinned upstream GeoJSON."""

import argparse
import hashlib
import json
from pathlib import Path
from urllib.request import urlopen


ASSETS = Path(__file__).resolve().parent
UPSTREAM = "https://raw.githubusercontent.com/nvkelso/natural-earth-vector/v5.1.2/geojson/"
SOURCE_HASHES = {
    "ne_110m_land": "9e0729ee253ca7d7a5c4ae9395fb1902264c5377c52e224d13dd85010e2835d9",
    "ne_50m_populated_places": "da4662b7bbfeb897d02f228c5839131dce27acff5717630f91ccff4f67828ee7",
    "ne_10m_populated_places": "9b8e3de09048ef00dfc70357dbb9fa324493f214b5e0ae4daf1aa79a8d10116b",
}

NAME_FIELDS = {
    "zh-CN": "NAME_ZH", "zh-TW": "NAME_ZHT", "ja-JP": "NAME_JA",
    "ko-KR": "NAME_KO", "de-DE": "NAME_DE", "fr-FR": "NAME_FR", "es-ES": "NAME_ES",
}

US_AREAS = {
    "Alabama": "AL", "Alaska": "AK", "Arizona": "AZ", "Arkansas": "AR", "California": "CA",
    "Colorado": "CO", "Connecticut": "CT", "Delaware": "DE", "District of Columbia": "DC",
    "Florida": "FL", "Georgia": "GA", "Hawaii": "HI", "Idaho": "ID", "Illinois": "IL",
    "Indiana": "IN", "Iowa": "IA", "Kansas": "KS", "Kentucky": "KY", "Louisiana": "LA",
    "Maine": "ME", "Maryland": "MD", "Massachusetts": "MA", "Michigan": "MI",
    "Minnesota": "MN", "Mississippi": "MS", "Missouri": "MO", "Montana": "MT",
    "Nebraska": "NE", "Nevada": "NV", "New Hampshire": "NH", "New Jersey": "NJ",
    "New Mexico": "NM", "New York": "NY", "North Carolina": "NC", "North Dakota": "ND",
    "Ohio": "OH", "Oklahoma": "OK", "Oregon": "OR", "Pennsylvania": "PA", "Rhode Island": "RI",
    "South Carolina": "SC", "South Dakota": "SD", "Tennessee": "TN", "Texas": "TX",
    "Utah": "UT", "Vermont": "VT", "Virginia": "VA", "Washington": "WA",
    "West Virginia": "WV", "Wisconsin": "WI", "Wyoming": "WY",
}
CA_AREAS = {
    "Alberta": "AB", "British Columbia": "BC", "Manitoba": "MB", "New Brunswick": "NB",
    "Newfoundland and Labrador": "NL", "Nova Scotia": "NS", "Northwest Territories": "NT",
    "Nunavut": "NU", "Ontario": "ON", "Prince Edward Island": "PE", "Quebec": "QC",
    "Québec": "QC", "Saskatchewan": "SK", "Yukon": "YT",
}
COUNTRY_NAMES = {
    "United States of America": "United States",
    "Hong Kong S.A.R.": "Hong Kong",
    "Macau S.A.R": "Macao",
}


def features(layer, source_dir):
    filename = layer + ".geojson"
    if source_dir is None:
        with urlopen(UPSTREAM + filename, timeout=45) as response:
            payload = response.read()
    else:
        payload = (source_dir / filename).read_bytes()
    if hashlib.sha256(payload).hexdigest() != SOURCE_HASHES[layer]:
        raise ValueError(f"Unexpected source digest for {filename}")
    return json.loads(payload)["features"]


def make_land(source_dir):
    def number(value):
        return f"{value:.2f}".rstrip("0").rstrip(".")

    paths = []
    for item in features("ne_110m_land", source_dir):
        geometry = item["geometry"]
        polygons = [geometry["coordinates"]] if geometry["type"] == "Polygon" else geometry["coordinates"]
        for polygon in polygons:
            for ring in polygon:
                points = []
                for longitude, latitude in ring[:-1]:
                    point = f"{number(longitude + 180)},{number(90 - latitude)}"
                    if not points or points[-1] != point:
                        points.append(point)
                if len(set(points)) >= 3:
                    paths.append("M" + "L".join(points) + "Z")
    return "\n".join(paths) + "\n"


def make_city(item, mapping):
    source = item["properties"]
    longitude, latitude = item["geometry"]["coordinates"]
    name = mapping.get("name") or source["NAME_EN"] or source["NAME"]
    country = COUNTRY_NAMES.get(source["ADM0NAME"], source["ADM0NAME"])
    admin_area = mapping.get("adminArea", source["ADM1NAME"]) or ""
    names = {tag: source[field] for tag, field in NAME_FIELDS.items() if source[field]}
    aliases = [source[field] for field in ("NAME", "NAME_EN", "NAMEALT", "NAMEASCII", "NAMEPAR", "LABEL")]
    aliases.extend(names.values())
    names.update(mapping.get("names", {}))
    names = {tag: value for tag, value in names.items() if value != name}
    aliases = sorted({value for value in aliases if value and value != name and value not in names.values()})
    city = {
        "id": f"ne-{source['NE_ID']}",
        "name": name,
        "country": country,
        "countryCode": source["ISO_A2"] or "",
        "latitude": round(latitude, 4),
        "longitude": round(longitude, 4),
        "rank": source["SCALERANK"],
        "population": max(0, source["POP_MAX"]),
    }
    area_code = {"US": US_AREAS, "CA": CA_AREAS}.get(source["ISO_A2"], {}).get(admin_area)
    optional = {"adminArea": admin_area, "areaCode": area_code, "names": names, "aliases": aliases}
    city.update({key: value for key, value in optional.items() if value})
    city.update({key: value for key, value in mapping.items() if key != "names"})
    return city


def make_cities(source_dir):
    mappings = json.loads((ASSETS / "city-mappings.json").read_bytes())
    source = {
        str(item["properties"]["NE_ID"]): item
        for item in features("ne_50m_populated_places", source_dir)
        if item["properties"]["FEATURECLA"] not in {"Scientific station", "Historic place"}
    }
    missing = mappings.keys() - source.keys()
    if missing:
        source.update(
            (str(item["properties"]["NE_ID"]), item)
            for item in features("ne_10m_populated_places", source_dir)
            if str(item["properties"]["NE_ID"]) in missing
        )
    if unmatched := mappings.keys() - source.keys():
        raise ValueError(f"No Natural Earth city for mapping IDs {sorted(unmatched)}")
    cities = [make_city(item, mappings.get(city_id, {})) for city_id, item in source.items()]
    cities.sort(key=lambda city: (city["rank"], -city["population"], city["id"]))
    rows = [json.dumps(city, ensure_ascii=False, separators=(",", ":")) for city in cities]
    return "[\n" + ",\n".join(rows) + "\n]\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-dir", type=Path, help="Read the original GeoJSON from this directory")
    parser.add_argument("--check", action="store_true", help="Compare the generated bytes with the embedded resources")
    args = parser.parse_args()
    outputs = {"land.path": make_land(args.source_dir), "cities.json": make_cities(args.source_dir)}
    for filename, content in outputs.items():
        output = ASSETS / filename
        payload = content.encode("utf-8")
        if args.check:
            if output.read_bytes().replace(b"\r\n", b"\n") != payload:
                raise SystemExit(f"{filename} does not match the pinned sources")
        else:
            output.write_bytes(payload)


if __name__ == "__main__":
    main()
