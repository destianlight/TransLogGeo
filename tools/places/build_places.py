"""Build TransLog places data from an OSM .pbf (filtered with osmium first).

Writes roads.csv.gz, places.csv.gz, areas.csv.gz, info.json and summary.md.
Coordinates are WKT in "lon lat" order (what SQL Server geography expects).
Usage: python build_places.py <in.pbf> <out dir> <region> "<lat,lon;lat,lon>"
"""
import csv, gzip, json, math, os, sys, datetime
import osmium

PBF, OUT, REGION, TESTS_ARG = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
DATA_DATE = sys.argv[5] if len(sys.argv) > 5 else ""

ROADS = {"motorway", "trunk", "primary", "secondary", "tertiary", "unclassified",
         "residential", "living_street", "service", "track", "road", "pedestrian",
         "motorway_link", "trunk_link", "primary_link", "secondary_link", "tertiary_link"}
PLACES = {"city", "town", "village", "hamlet", "suburb", "neighbourhood", "quarter",
          "locality", "isolated_dwelling", "farm"}
ADMIN_LEVELS = {"4", "5", "6", "7", "8"}   # 4 province, 6 district or metro; local municipalities are 7 or 8 (checked on the first run)

TESTS = []
for part in TESTS_ARG.replace(" ", "").split(";"):
    if "," in part:
        la, lo = part.split(",")[:2]
        TESTS.append((float(la), float(lo)))


def near_test(lon, lat, d=0.05):
    return any(abs(lon - t[1]) < d and abs(lat - t[0]) < d for t in TESTS)


def metres(lat0, lon0, lat, lon):
    k = math.cos(math.radians(lat0))
    return (lon - lon0) * k * 111320.0, (lat - lat0) * 110540.0


def seg_dist(lat0, lon0, pts):
    best = 1e18
    xy = [metres(lat0, lon0, la, lo) for lo, la in pts]
    for (x1, y1), (x2, y2) in zip(xy, xy[1:]):
        dx, dy = x2 - x1, y2 - y1
        L = dx * dx + dy * dy
        t = 0.0 if L == 0 else max(0.0, min(1.0, -(x1 * dx + y1 * dy) / L))
        px, py = x1 + t * dx, y1 + t * dy
        best = min(best, math.hypot(px, py))
    return best


def in_ring(lon, lat, ring):
    inside = False
    for (x1, y1), (x2, y2) in zip(ring, ring[1:]):
        if (y1 > lat) != (y2 > lat) and lon < (x2 - x1) * (lat - y1) / (y2 - y1) + x1:
            inside = not inside
    return inside


def ring_pts(ring, dp=5):
    pts = []
    for n in ring:
        if not n.location.valid():
            continue
        p = (round(n.lon, dp), round(n.lat, dp))
        if not pts or pts[-1] != p:
            pts.append(p)
    if pts and pts[0] != pts[-1]:
        pts.append(pts[0])
    return pts


def wkt_pts(pts):
    return ", ".join(f"{x} {y}" for x, y in pts)


def opener(name):
    return gzip.open(os.path.join(OUT, name), "wt", newline="", encoding="utf-8")


class Handler(osmium.SimpleHandler):
    def __init__(self, rw, pw, aw):
        super().__init__()
        self.rw, self.pw, self.aw = rw, pw, aw
        self.n_roads = self.n_places = self.n_areas = 0
        self.test_roads, self.places, self.test_areas = [], [], []
        self.by_type, self.road_chars = {}, 0

    def node(self, n):
        p, name = n.tags.get("place"), n.tags.get("name")
        if p in PLACES and name and n.location.valid():
            lon, lat = round(n.location.lon, 6), round(n.location.lat, 6)
            self.pw.writerow([n.id, p, name, lon, lat])
            self.n_places += 1
            if TESTS:
                self.places.append((p, name, lon, lat))

    def way(self, w):
        h = w.tags.get("highway")
        if h not in ROADS:
            return
        name, ref = w.tags.get("name", ""), w.tags.get("ref", "")
        if not (name or ref):
            return
        pts = []
        for nd in w.nodes:
            if not nd.location.valid():
                continue
            p = (round(nd.location.lon, 5), round(nd.location.lat, 5))  # about 1 m
            if not pts or pts[-1] != p:
                pts.append(p)
        if len(pts) < 2:
            return
        self.rw.writerow([w.id, h, name, ref, f"LINESTRING({wkt_pts(pts)})"])
        self.n_roads += 1
        self.by_type[h] = self.by_type.get(h, 0) + 1
        self.road_chars += len(name) + len(ref) + 12 * len(pts)
        if TESTS and any(near_test(x, y) for x, y in pts[:: max(1, len(pts) // 20)] + [pts[-1]]):
            self.test_roads.append((h, name, ref, pts))

    def area(self, a):
        if a.tags.get("boundary") != "administrative":
            return
        lvl, name = a.tags.get("admin_level"), a.tags.get("name")
        if lvl not in ADMIN_LEVELS or not name:
            return
        polys = []
        for outer in a.outer_rings():
            o = ring_pts(outer)
            if len(o) < 4:
                continue
            inners = [r for r in (ring_pts(i) for i in a.inner_rings(outer)) if len(r) >= 4]
            polys.append([o] + inners)
        if not polys:
            return
        body = ", ".join("(" + ", ".join(f"({wkt_pts(r)})" for r in poly) + ")" for poly in polys)
        kind = "way" if a.from_way() else "relation"
        self.aw.writerow([f"{kind[0]}{a.orig_id()}", lvl, name, f"MULTIPOLYGON({body})"])
        self.n_areas += 1
        if TESTS:
            for la, lo in TESTS:
                for poly in polys:
                    if in_ring(lo, la, poly[0]) and not any(in_ring(lo, la, r) for r in poly[1:]):
                        self.test_areas.append((la, lo, lvl, name))
                        break


os.makedirs(OUT, exist_ok=True)
with opener("roads.csv.gz") as rf, opener("places.csv.gz") as pf, opener("areas.csv.gz") as af:
    rw, pw, aw = csv.writer(rf), csv.writer(pf), csv.writer(af)
    rw.writerow(["osm_id", "highway", "name", "ref", "wkt"])
    pw.writerow(["osm_id", "place", "name", "lon", "lat"])
    aw.writerow(["osm_id", "admin_level", "name", "wkt"])
    h = Handler(rw, pw, aw)
    h.apply_file(PBF, locations=True, idx="flex_mem")

sizes = {f: os.path.getsize(os.path.join(OUT, f)) for f in ("roads.csv.gz", "places.csv.gz", "areas.csv.gz")}
info = {
    "region": REGION,
    "data_date": DATA_DATE,
    "built_at": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    "counts": {"roads": h.n_roads, "places": h.n_places, "areas": h.n_areas},
    "roads_by_type": dict(sorted(h.by_type.items(), key=lambda kv: -kv[1])),
    "bytes": sizes,
    "format": "CSV, UTF-8, gzip; WKT in lon lat order (SRID 4326)",
    "attribution": "© OpenStreetMap contributors",
    "license": "ODbL 1.0 (https://opendatacommons.org/licenses/odbl/)",
}
with open(os.path.join(OUT, "info.json"), "w", encoding="utf-8") as f:
    json.dump(info, f, indent=2, ensure_ascii=False)

mb = lambda b: f"{b / 1048576:.1f} MB"
lines = [f"## Places data: {REGION}", "",
         f"OSM data date: **{DATA_DATE or 'unknown'}**", "",
         "| File | Rows | Size (gzip) |", "| --- | --- | --- |",
         f"| roads.csv.gz | {h.n_roads:,} | {mb(sizes['roads.csv.gz'])} |",
         f"| places.csv.gz | {h.n_places:,} | {mb(sizes['places.csv.gz'])} |",
         f"| areas.csv.gz | {h.n_areas:,} | {mb(sizes['areas.csv.gz'])} |", "",
         f"Road text unpacked: about {mb(h.road_chars)}", "",
         "| Road type | Rows |", "| --- | --- |"]
lines += [f"| {k} | {v:,} |" for k, v in sorted(h.by_type.items(), key=lambda kv: -kv[1])]
lines.append("")
for la, lo in TESTS:
    lines.append(f"### Test point {la:.6f},{lo:.6f}")
    rs = sorted(((seg_dist(la, lo, pts), hw, nm, rf) for hw, nm, rf, pts in h.test_roads))[:3]
    for d, hw, nm, rf in rs:
        lines.append(f"- Road: **{nm or rf}**{' (' + rf + ')' if nm and rf else ''} · {hw} · {d:.0f} m")
    if not rs:
        lines.append("- Road: none within about 5 km")
    ps = sorted((math.hypot(*metres(la, lo, y, x)), p, n) for p, n, x, y in h.places)[:3]
    for d, p, n in ps:
        lines.append(f"- Place: **{n}** · {p} · {d / 1000:.1f} km")
    for a_la, a_lo, lvl, n in sorted(h.test_areas, key=lambda t: t[2]):
        if (a_la, a_lo) == (la, lo):
            lines.append(f"- Area level {lvl}: **{n}**")
    lines.append("")
lines.append("© OpenStreetMap contributors · ODbL 1.0")
with open(os.path.join(OUT, "summary.md"), "w", encoding="utf-8") as f:
    f.write("\n".join(lines) + "\n")
print("\n".join(lines))
