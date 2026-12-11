"""Split frame parts around an opening (a window frame, a hatch surround) into four near-convex pieces.

Every custom part collides as its convex hull, so a frame's collider fills its opening (an invisible wall, and
anything behind the opening sits inside the frame's collider). This cuts a frame into two full-length bars and two
short bars between them, so each piece's hull follows its own outline. Headless, with the project's own
part_split_tools.cut_object (capped cuts).

    blender --background --factory-startup --python Blender/headless/split_frame_openings.py -- <config.json>

config.json:
    { "repo": "C:/.../ShipbreakerShipbuilder",
      "in":   "C:/.../frames",          # meshdump JSON of each frame (bridge: {op:"meshdump", asset, out})
      "out":  "C:/.../pieces",          # one meshdump-layout JSON per piece + report.json
      "frames": [ { "name": "A_305", "mesh": "Fore_Section.305_pads" }, ... ],
      "delta": 0.002, "gap": 0.0008, "minShellArea": 1.0 }

Per frame (mesh in the part's local coordinates):
  * The frame normal is the largest group of parallel faces. The opening's four walls are the in-plane faces of the
    big shells (loose pieces of at least minShellArea m2; small joint pads and tabs are left out) that face the
    opening's centre, grouped by direction. A wall's clear line is its innermost vertex.
  * The walls of the longer opening edges get full-length bars: a cut `delta` m inside the opening from each, so a
    lip along that edge stays with its bar; then the middle (the two short bars and the empty opening) is cut through
    the opening's centre. Neighbouring pieces are `gap` m apart (user guide: 0.5 to 1 mm, so they joint).
  * Frames built from several overlapping shells are cut shell by shell, so every shell gets its own cap.
  * Checks per piece: points of the opening inside its convex hull (must be 0), open and non-manifold edges.
  * Export: every triangle takes position, normal and UVs from the original triangle under its centre (barycentric:
    the hull's shading normals and UVs stay as they were). Cap triangles get a flat normal and a planar mapping at
    the frame's own texel density, anchored on the middle of its largest face (the plain tile it already uses).
Pieces: the original name keeps the first full-length bar; the others are <name>_2, _3 and _4.
Then in Unity (bridge): meshassign the first piece onto the original part, meshparts the others from it."""
import bpy, bmesh, json, sys, os
from mathutils import Vector
from mathutils.bvhtree import BVHTree
import numpy as np

cfg = json.load(open(sys.argv[sys.argv.index("--") + 1]))
sys.path.insert(0, os.path.join(cfg["repo"], "Blender", "blender_scripts", "startup"))
import part_split_tools as pst

DELTA = cfg.get("delta", 0.002)
GAP = cfg.get("gap", 0.0008)
MIN_SHELL = cfg.get("minShellArea", 1.0)
os.makedirs(cfg["out"], exist_ok=True)


def load(mesh_name):
    j = json.load(open(os.path.join(cfg["in"], mesh_name + ".json")))
    P = [Vector(j["pos"][i:i + 3]) for i in range(0, len(j["pos"]), 3)]
    N = [Vector(j["nrm"][i:i + 3]) for i in range(0, len(j["nrm"]), 3)]
    U0 = [tuple(j["uv0"][i:i + 2]) for i in range(0, len(j["uv0"]), 2)]
    U1 = [tuple(j["uv1"][i:i + 2]) for i in range(0, len(j["uv1"]), 2)]
    T = [tuple(j["tri"][i:i + 3]) for i in range(0, len(j["tri"]), 3)]
    return P, N, U0, U1, T


def shells(name, P, T):
    """Welded mesh split into one object per loose shell; also returns (object, area) pairs."""
    bm = bmesh.new()
    bv = [bm.verts.new(p) for p in P]
    for t in T:
        try:
            bm.faces.new([bv[i] for i in t])
        except ValueError:
            pass
    bmesh.ops.remove_doubles(bm, verts=bm.verts[:], dist=0.0002)
    bm.faces.ensure_lookup_table()
    seen, groups = set(), []
    for f in bm.faces:
        if f.index in seen:
            continue
        seen.add(f.index); st = [f]; g = [f]
        while st:
            x = st.pop()
            for e in x.edges:
                for y in e.link_faces:
                    if y.index not in seen:
                        seen.add(y.index); st.append(y); g.append(y)
        groups.append(set(x.index for x in g))
    out = []
    for k, g in enumerate(groups):
        b = bm.copy()
        b.faces.ensure_lookup_table()
        bmesh.ops.delete(b, geom=[f for f in b.faces if f.index not in g], context='FACES')
        bmesh.ops.delete(b, geom=[v for v in b.verts if not v.link_faces], context='VERTS')
        area = sum(f.calc_area() for f in b.faces)
        me = bpy.data.meshes.new("%s_s%d" % (name, k)); b.to_mesh(me); b.free()
        ob = bpy.data.objects.new(me.name, me); bpy.context.scene.collection.objects.link(ob)
        out.append((ob, area))
    bm.free()
    return out


def dup(ob):
    o = ob.copy(); o.data = ob.data.copy()
    bpy.context.scene.collection.objects.link(o)
    return o


def cut_set(objs, co, no, keep):
    """Cut every shell object along (co, no), keeping 'BACK' (behind the normal) or 'FRONT'. Shells wholly on the
    dropped side are left out; shells wholly on the kept side pass unchanged."""
    out, bad = [], 0
    for ob in objs:
        side = [(v.co - co).dot(no) for v in ob.data.vertices]
        if not side:
            continue
        if keep == 'BACK' and max(side) < 1e-5 or keep == 'FRONT' and min(side) > -1e-5:
            out.append(ob); continue
        if keep == 'BACK' and min(side) >= -1e-5 or keep == 'FRONT' and max(side) <= 1e-5:
            continue
        r, b = pst.cut_object(ob, co, no, keep=keep, fill=True, loose=False)
        out += r; bad += b
    return out, bad


def joined(objs, name):
    bm = bmesh.new()
    for ob in objs:
        bm.from_mesh(ob.data)
    me = bpy.data.meshes.new(name); bm.to_mesh(me); bm.free()
    ob = bpy.data.objects.new(name, me); bpy.context.scene.collection.objects.link(ob)
    return ob


report = {}
for fr in cfg["frames"]:
    obj_name, mesh_name = fr["name"], fr["mesh"]
    P, N, U0, U1, T = load(mesh_name)
    HAS1 = len(U1) == len(P)
    if not HAS1:
        U1 = [(0.0, 0.0)] * len(P)
    tri_n = [(P[b] - P[a]).cross(P[c] - P[a]) for a, b, c in T]
    tri_area = [n.length / 2 for n in tri_n]
    tri_n = [n.normalized() if n.length > 1e-12 else Vector((0, 0, 1)) for n in tri_n]

    sh = shells(obj_name, P, T)
    big = [o for o, a in sh if a >= MIN_SHELL]
    big_pts = [v.co.copy() for o in big for v in o.data.vertices]

    # frame normal: largest group of parallel faces
    groups = []
    for i, n in enumerate(tri_n):
        for g in groups:
            if abs(g[0].dot(n)) > 0.995:
                g[1] += tri_area[i]; break
        else:
            groups.append([n.copy(), tri_area[i]])
    n0 = max(groups, key=lambda g: g[1])[0].normalized()
    lo = Vector([min(p[k] for p in big_pts) for k in range(3)]); hi = Vector([max(p[k] for p in big_pts) for k in range(3)])
    centre = (lo + hi) / 2

    # opening walls, from the big shells only
    walls = []
    for ob in big:
        me = ob.data
        for poly in me.polygons:
            n = poly.normal
            if abs(n.dot(n0)) > 0.15 or poly.area < 1e-6:
                continue
            npl = (n - n0 * n.dot(n0)).normalized()
            if npl.dot(centre - poly.center) <= 0:
                continue
            vs = [me.vertices[k].co.copy() for k in poly.vertices]
            for w in walls:
                if w["n"].dot(npl) > 0.98:
                    w["area"] += poly.area; w["v"] += vs; break
            else:
                walls.append({"n": npl, "area": poly.area, "v": vs})
    walls.sort(key=lambda w: -w["area"])
    walls = walls[:4]
    for w in walls:
        w["d"] = max(w["n"].dot(v) for v in w["v"])
        along = w["n"].cross(n0).normalized()
        w["len"] = max(along.dot(v) for v in w["v"]) - min(along.dot(v) for v in w["v"])
    pairs = [(walls[i], walls[k]) for i in range(len(walls)) for k in range(i + 1, len(walls))
             if walls[i]["n"].dot(walls[k]["n"]) < -0.95]
    assert len(pairs) == 2, (obj_name, [(tuple(round(c, 3) for c in w["n"]), round(w["area"], 3)) for w in walls])
    full, side = sorted(pairs, key=lambda pr: -(pr[0]["len"] + pr[1]["len"]))

    all_shells = [o for o, a in sh]
    pieces, bad = [], 0
    rest = all_shells
    for w in full:
        n = w["n"]; co = n * (w["d"] + DELTA)
        bar, b1 = cut_set([dup(o) for o in rest], co, n, 'BACK')
        rest, b2 = cut_set(rest, co + n * GAP, n, 'FRONT')
        pieces.append(bar); bad += b1 + b2
    ns = side[0]["n"]
    dmid = (side[0]["d"] - side[1]["d"]) / 2
    co = ns * dmid
    a, b1 = cut_set([dup(o) for o in rest], co - ns * (GAP / 2), ns, 'BACK')
    b, b2 = cut_set(rest, co + ns * (GAP / 2), ns, 'FRONT')
    pieces += [a, b]; bad += b1 + b2
    names = [obj_name] + ["%s_%d" % (obj_name, k) for k in range(2, len(pieces) + 1)]
    pobs = [joined(objs, nm) for objs, nm in zip(pieces, names)]

    # opening sample points: at least 2 cm inside all four walls (opposite walls need not be parallel: openings
    # taper), across the frame's thickness
    W4 = [(np.array(w["n"][:]), w["d"]) for w in list(full) + list(side)]
    th = [n0.dot(p) for p in big_pts]
    M = np.array([full[0]["n"][:], ns[:], n0[:]])
    samples = []
    for s in np.linspace(-0.05, 1.05, 31):
        for t in np.linspace(-0.05, 1.05, 31):
            for h in np.linspace(min(th) + 0.01, max(th) - 0.01, 5):
                d1 = full[0]["d"] + 0.02 + s * (-full[1]["d"] - full[0]["d"] - 0.04)
                d2 = side[0]["d"] + 0.02 + t * (-side[1]["d"] - side[0]["d"] - 0.04)
                x = np.linalg.solve(M, np.array([d1, d2, h]))
                if all(n @ x - d >= 0.02 for n, d in W4):
                    samples.append(x)
    samples = np.array(samples)

    def where(ob):
        """For the opening points inside ob's hull: distance to the two nearest opening walls (sorted), worst case."""
        nrm, off = pst._hull_planes([v.co.copy() for v in ob.data.vertices])
        if nrm is None:
            return []
        pts = samples[(-(samples @ nrm.T - off).max(axis=1)) > 0.001]
        out = []
        for p in pts:
            ds = sorted(float(n @ p - d) for n, d in W4)
            out.append([round(ds[0], 3), round(ds[1], 3)])
        return sorted(out, key=lambda x: -x[1])[:5]

    def blocked(ob):
        nrm, off = pst._hull_planes([v.co.copy() for v in ob.data.vertices])
        if nrm is None:
            return 0
        return int(((-(samples @ nrm.T - off).max(axis=1)) > 0.001).sum())

    src_all = joined([o for o, a in sh], obj_name + "_orig")
    rep = {"samples": len(samples), "orig_blocked": blocked(src_all), "unfilled_loops": bad, "pieces": [],
           "frame_normal": [round(c, 5) for c in n0], "full_walls": [[round(c, 5) for c in w["n"]] for w in full],
           "shell_areas": [round(a, 3) for o, a in sh], "orig_health": pst.part_health(src_all)}

    # export
    bvh = BVHTree.FromPolygons(P, T, all_triangles=True)
    bigtri = max(range(len(T)), key=lambda i: tri_area[i] if abs(tri_n[i].dot(n0)) > 0.99 else 0)

    def density(U):
        a, b, c = T[bigtri]; r = []
        for x, y in ((a, b), (a, c)):
            e = (P[y] - P[x]).length
            if e > 1e-6:
                r.append((Vector(U[y]) - Vector(U[x])).length / e)
        return sum(r) / len(r) if r else 0.0

    d0, d1 = density(U0), density(U1)
    a_, b_, c_ = T[bigtri]
    anc0 = tuple((U0[a_][k] + U0[b_][k] + U0[c_][k]) / 3 for k in range(2))
    anc1 = tuple((U1[a_][k] + U1[b_][k] + U1[c_][k]) / 3 for k in range(2))
    rep["cap_uv"] = {"density_uv0": d0, "anchor_uv0": anc0}

    def bary(p, i):
        a, b, c = (P[k] for k in T[i])
        v0, v1, v2 = b - a, c - a, p - a
        d00, d01, d11, d20, d21 = v0.dot(v0), v0.dot(v1), v1.dot(v1), v2.dot(v0), v2.dot(v1)
        den = d00 * d11 - d01 * d01
        if abs(den) < 1e-18:
            return (1.0, 0.0, 0.0)
        v = (d11 * d20 - d01 * d21) / den; w = (d00 * d21 - d01 * d20) / den
        return (1 - v - w, v, w)

    for ob in pobs:
        h = pst.part_health(ob)
        bm = bmesh.new(); bm.from_mesh(ob.data)
        bmesh.ops.triangulate(bm, faces=bm.faces[:])
        pos, nrm, uv0, uv1, tri = [], [], [], [], []
        caps = 0
        for f in bm.faces:
            f.normal_update()
            if f.calc_area() < 1e-10:
                continue
            cen = f.calc_center_median()
            # overlapping shells: take the nearest original triangle that faces the same way
            src = None
            for loc, fn, idx, dist in sorted(bvh.find_nearest_range(cen, 5e-4), key=lambda r: r[3]):
                if tri_n[idx].dot(f.normal) > 0.95:
                    src = idx; break
            if src is None:
                caps += 1
                fnn = f.normal.normalized()
                ax = fnn.cross(Vector((0, 0, 1)) if abs(fnn.z) < 0.9 else Vector((1, 0, 0))).normalized(); ay = fnn.cross(ax)
            for v in f.verts:
                p = v.co
                if src is not None:
                    w = bary(p, src); ks = T[src]
                    n = (N[ks[0]] * w[0] + N[ks[1]] * w[1] + N[ks[2]] * w[2]).normalized()
                    u0 = tuple(U0[ks[0]][q] * w[0] + U0[ks[1]][q] * w[1] + U0[ks[2]][q] * w[2] for q in range(2))
                    u1 = tuple(U1[ks[0]][q] * w[0] + U1[ks[1]][q] * w[1] + U1[ks[2]][q] * w[2] for q in range(2))
                else:
                    n = f.normal.normalized(); rel = p - cen
                    u0 = (anc0[0] + rel.dot(ax) * d0, anc0[1] + rel.dot(ay) * d0)
                    u1 = (anc1[0] + rel.dot(ax) * d1, anc1[1] + rel.dot(ay) * d1)
                tri.append(len(pos) // 3)
                pos += [p.x, p.y, p.z]; nrm += [n.x, n.y, n.z]; uv0 += list(u0); uv1 += list(u1)
        bm.free()
        json.dump({"name": ob.name, "pos": pos, "nrm": nrm, "uv0": uv0, "uv1": uv1 if HAS1 else [], "tri": tri},
                  open(os.path.join(cfg["out"], ob.name + ".json"), "w"))
        vs = np.array(pos).reshape(-1, 3)
        # which shells of the piece put opening points inside its hull
        bmx = bmesh.new(); bmx.from_mesh(ob.data); bmx.verts.index_update()
        isl = pst._islands(bmx); cov = []
        for g in isl:
            bmx.verts.ensure_lookup_table(); pts = [bmx.verts[k].co.copy() for k in g]
            if len(pts) >= 4:
                nr, of = pst._hull_planes(pts)
                if nr is not None:
                    c = int(((-(samples @ nr.T - of).max(axis=1)) > 0.001).sum())
                    if c: cov.append({"verts": len(g), "blocked": c, "min": [round(min(p[k] for p in pts), 3) for k in range(3)], "max": [round(max(p[k] for p in pts), 3) for k in range(3)]})
        bmx.free()
        rep["pieces"].append({"name": ob.name, "blocked": blocked(ob), "blockedAt": where(ob), "open": h["open"], "nonmanifold": h["nonmanifold"],
                              "shells": h["pieces"], "tris": len(tri) // 3, "capTris": caps,
                              "min": [round(x, 4) for x in vs.min(0)], "max": [round(x, 4) for x in vs.max(0)]})
    report[obj_name] = rep
    print("=====", obj_name, "opening points in original hull %d/%d, unfilled loops %d, original open %d nonmanifold %d shells %d"
          % (rep["orig_blocked"], rep["samples"], bad, rep["orig_health"]["open"], rep["orig_health"]["nonmanifold"],
             rep["orig_health"]["pieces"]))
    for p in rep["pieces"]:
        print("   ", p)

json.dump(report, open(os.path.join(cfg["out"], "report.json"), "w"), indent=1, default=str)
