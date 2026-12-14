// Moldability check in seconds: one faceting pass of the body (the same data NX's Draft Analysis
// colours), then per face: draft angle range against the pull direction, faces that cross the
// parting, undercuts (a ray from the face along its demold direction hits the part) and wall
// thickness (a ray into the material). Optionally shows NX's own Draft Analysis display.
// C# 5 syntax only.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NXOpen;
using NXOpen.UF;
using NxMcp;

namespace NxMcpOps
{
    public static partial class Ops
    {
        sealed class Facet
        {
            public double[] C;      // centroid
            public double[] N;      // unit normal (outward)
            public double Area;
            public double Draft;    // degrees, + toward the pull direction
            public double[] T;      // triangle vertices x0 y0 z0 x1 ... z2
            public double R;        // bounding radius about C
        }

        sealed class FaceStat
        {
            public Face Face;
            public int Index;
            public double Area, MinDraft = 90, MaxDraft = -90;
            public double NoDraftArea, PlusArea, MinusArea, BlockedArea, SampledArea;
            public double MinThick = double.MaxValue, MaxThick;
            public List<Facet> Facets = new List<Facet>();
        }

        [Op(Undo = false, Doc = "Injection-moulding check: draft per face, undercuts, faces crossing the parting, wall thickness. Fast (faceted body + ray casts).")]
        public static object mold_check(Ctx c, Dictionary<string, object> p)
        {
            var sw = Stopwatch.StartNew();
            Part part = H.Work();
            Body body = H.Body(c, P.Get(p, "body"));
            Vector3d pull = H.Unit(H.Dir(P.Get(p, "pull") ?? "+Z", "pull"));
            double minDraft = P.Num(p, "min_draft", 1.0);
            bool doUnder = P.Bool(p, "undercuts", true);
            bool doThick = P.Bool(p, "thickness", true);
            double minWall = P.Num(p, "min_wall", 0);
            double maxWall = P.Num(p, "max_wall", 0);
            int limit = P.Int(p, "limit", 25);
            UFSession uf = H.UF;

            // ------------------------------------------------------------ facets
            double[] box = H.BBox(body);
            double size = Math.Sqrt(Math.Pow(box[3] - box[0], 2) + Math.Pow(box[4] - box[1], 2) + Math.Pow(box[5] - box[2], 2));
            UFFacet.Parameters fp = new UFFacet.Parameters();
            uf.Facet.AskDefaultParameters(out fp);
            fp.max_facet_edges = 3;
            fp.specify_surface_tolerance = true;
            fp.surface_dist_tolerance = Math.Max(size * 0.002, 0.005);
            fp.surface_angular_tolerance = 0.15;
            fp.specify_max_facet_size = true;
            fp.max_facet_size = Math.Max(size * 0.05, 0.5);
            fp.store_face_tags = true;
            Tag model;
            uf.Facet.FacetSolid(body.Tag, ref fp, out model);
            var stats = new Dictionary<Tag, FaceStat>();
            Face[] faces = body.GetFaces();
            for (int i = 0; i < faces.Length; i++) stats[faces[i].Tag] = new FaceStat { Face = faces[i], Index = i };
            int nFacets = 0;
            try
            {
                int fid = UFConstants.UF_FACET_NULL_FACET_ID;
                double[,] vx = new double[3, 3], nv = new double[3, 3];
                while (true)
                {
                    uf.Facet.CycleFacets(model, ref fid);
                    if (fid == UFConstants.UF_FACET_NULL_FACET_ID) break;
                    int nv1, nv2;
                    uf.Facet.AskNumVertsInFacet(model, fid, out nv1);
                    if (nv1 != 3) continue;
                    uf.Facet.AskVerticesOfFacet(model, fid, out nv1, vx);
                    uf.Facet.AskNormalsOfFacet(model, fid, out nv2, nv);
                    Tag ft;
                    uf.Facet.AskSolidFaceOfFacet(model, fid, out ft);
                    FaceStat fs;
                    if (!stats.TryGetValue(ft, out fs)) continue;
                    double ax = vx[1, 0] - vx[0, 0], ay = vx[1, 1] - vx[0, 1], az = vx[1, 2] - vx[0, 2];
                    double bx = vx[2, 0] - vx[0, 0], by = vx[2, 1] - vx[0, 1], bz = vx[2, 2] - vx[0, 2];
                    double cx = ay * bz - az * by, cy = az * bx - ax * bz, cz = ax * by - ay * bx;
                    double area = 0.5 * Math.Sqrt(cx * cx + cy * cy + cz * cz);
                    if (area < 1e-12) continue;
                    double nx = nv[0, 0] + nv[1, 0] + nv[2, 0], ny = nv[0, 1] + nv[1, 1] + nv[2, 1], nz = nv[0, 2] + nv[1, 2] + nv[2, 2];
                    double nl = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                    if (nl < 1e-12) { nx = cx; ny = cy; nz = cz; nl = 2 * area; }
                    nx /= nl; ny /= nl; nz /= nl;
                    double dot = Math.Max(-1, Math.Min(1, nx * pull.X + ny * pull.Y + nz * pull.Z));
                    var fc = new Facet
                    {
                        C = new[] { (vx[0, 0] + vx[1, 0] + vx[2, 0]) / 3, (vx[0, 1] + vx[1, 1] + vx[2, 1]) / 3, (vx[0, 2] + vx[1, 2] + vx[2, 2]) / 3 },
                        N = new[] { nx, ny, nz },
                        Area = area,
                        Draft = Math.Asin(dot) * 180 / Math.PI,
                        T = new[] { vx[0, 0], vx[0, 1], vx[0, 2], vx[1, 0], vx[1, 1], vx[1, 2], vx[2, 0], vx[2, 1], vx[2, 2] },
                    };
                    for (int k = 0; k < 3; k++)
                        fc.R = Math.Max(fc.R, Math.Sqrt(Math.Pow(fc.T[3 * k] - fc.C[0], 2) + Math.Pow(fc.T[3 * k + 1] - fc.C[1], 2) + Math.Pow(fc.T[3 * k + 2] - fc.C[2], 2)));
                    nFacets++;
                    fs.Area += area;
                    fs.MinDraft = Math.Min(fs.MinDraft, fc.Draft);
                    fs.MaxDraft = Math.Max(fs.MaxDraft, fc.Draft);
                    if (Math.Abs(fc.Draft) < minDraft - 1e-6) fs.NoDraftArea += area;
                    else if (fc.Draft > 0) fs.PlusArea += area;
                    else fs.MinusArea += area;
                    fs.Facets.Add(fc);
                }
            }
            finally
            {
                try { uf.Obj.DeleteObject(model); } catch (Exception) { }
            }
            long tFacet = sw.ElapsedMilliseconds;

            // ------------------------------------------------------------ rays
            double eps = Math.Max(size * 1e-5, 1e-4);
            double[] ident = { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
            Tag[] bodies = { body.Tag };
            int rays = 0;
            Func<double[], double[], Tag, double> firstHit = (o, d, self) =>
            {
                int n;
                UFModl.RayHitPointInfo[] hits;
                rays++;
                uf.Modl.TraceARay(1, bodies, o, d, ident, 16, out n, out hits);
                double best = double.MaxValue;
                for (int i = 0; i < n; i++)
                {
                    double dx = hits[i].hit_point[0] - o[0], dy = hits[i].hit_point[1] - o[1], dz = hits[i].hit_point[2] - o[2];
                    double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (dist < 3 * eps) continue;
                    if (dist < best) best = dist;
                }
                return best;
            };
            int perFace = P.Int(p, "samples_per_face", 24);
            List<Facet> all = stats.Values.SelectMany(x => x.Facets).ToList();
            var thickSamples = new List<KeyValuePair<double, double>>();   // ray thickness, area
            double maxThick = 0;
            foreach (FaceStat fs in stats.Values)
            {
                if (fs.Facets.Count == 0) continue;
                // evenly spread samples over the face's facets, largest first
                var sample = fs.Facets.Count <= perFace ? fs.Facets
                    : fs.Facets.Where((f, i) => i % (int)Math.Ceiling(fs.Facets.Count / (double)perFace) == 0).ToList();
                double scale = fs.Area / Math.Max(sample.Sum(f => f.Area), 1e-12);
                foreach (Facet f in sample)
                {
                    fs.SampledArea += f.Area * scale;
                    if (doUnder && Math.Abs(f.Draft) >= minDraft)
                    {
                        double s = f.Draft > 0 ? 1 : -1;
                        double[] o = { f.C[0] + f.N[0] * eps * 4, f.C[1] + f.N[1] * eps * 4, f.C[2] + f.N[2] * eps * 4 };
                        double[] d = { pull.X * s, pull.Y * s, pull.Z * s };
                        if (firstHit(o, d, fs.Face.Tag) < double.MaxValue) fs.BlockedArea += f.Area * scale;
                    }
                    if (doThick)
                    {
                        double[] o = { f.C[0] - f.N[0] * eps * 4, f.C[1] - f.N[1] * eps * 4, f.C[2] - f.N[2] * eps * 4 };
                        double[] d = { -f.N[0], -f.N[1], -f.N[2] };
                        double t = firstHit(o, d, fs.Face.Tag);
                        if (t < double.MaxValue)
                        {
                            t += eps * 4;
                            // inscribed sphere at the middle of the ray: a solid boss is as thick as its
                            // diameter, not its length
                            // (thin walls are judged by the ray through the wall; the sphere underestimates
                            // near a face's rim, which only makes the thick-wall check conservative)
                            double[] m = { f.C[0] - f.N[0] * t / 2, f.C[1] - f.N[1] * t / 2, f.C[2] - f.N[2] * t / 2 };
                            double ts = Math.Min(t, 2 * NearestFacet(all, m, t / 2));
                            fs.MinThick = Math.Min(fs.MinThick, t);
                            fs.MaxThick = Math.Max(fs.MaxThick, ts);
                            thickSamples.Add(new KeyValuePair<double, double>(t, f.Area * scale));
                            maxThick = Math.Max(maxThick, ts);
                        }
                    }
                }
            }
            long tRays = sw.ElapsedMilliseconds - tFacet;

            // ------------------------------------------------------------ verdicts
            var problems = new List<object>();
            double totalArea = stats.Values.Sum(f => f.Area);
            int nNoDraft = 0, nUnder = 0, nCross = 0, nThin = 0, nThick = 0;
            double nominal = 0;
            if (thickSamples.Count > 0)
            {
                var sorted = thickSamples.OrderBy(x => x.Key).ToList();
                double half = sorted.Sum(x => x.Value) / 2, acc = 0;
                foreach (var kv in sorted) { acc += kv.Value; if (acc >= half) { nominal = kv.Key; break; } }
            }
            foreach (FaceStat fs in stats.Values.OrderByDescending(f => f.Area))
            {
                if (fs.Area <= 0) continue;
                var issues = new List<string>();
                double noDraftFrac = fs.NoDraftArea / fs.Area;
                if (noDraftFrac > 0.01)
                {
                    nNoDraft++;
                    issues.Add("draft below " + P.Fmt(minDraft) + " deg on " + Pct(noDraftFrac) + " of the face (min |draft| " +
                               P.Fmt(Math.Round(MinAbsDraft(fs), 2)) + " deg)");
                }
                if (fs.PlusArea > 0.01 * fs.Area && fs.MinusArea > 0.01 * fs.Area)
                {
                    nCross++;
                    issues.Add("face turns from the cavity side to the core side: the parting line runs across it (split the face or move the parting)");
                }
                if (fs.BlockedArea > 0.02 * fs.Area)
                {
                    nUnder++;
                    issues.Add("undercut: " + Pct(fs.BlockedArea / fs.Area) + " of the face is blocked by the part in its demold direction (side action or lifter needed, or redesign)");
                }
                if (fs.MinThick < double.MaxValue)
                {
                    if (minWall > 0 && fs.MinThick < minWall - 1e-6) { nThin++; issues.Add("wall " + P.Fmt(Math.Round(fs.MinThick, 3)) + " thinner than min_wall " + P.Fmt(minWall)); }
                    if (maxWall > 0 && fs.MaxThick > maxWall + 1e-6) { nThick++; issues.Add("wall " + P.Fmt(Math.Round(fs.MaxThick, 3)) + " thicker than max_wall " + P.Fmt(maxWall) + " (sink marks, long cooling)"); }
                }
                if (issues.Count == 0) continue;
                FaceInfo fi = H.Describe(fs.Face, fs.Index);
                var row = H.D("face", fs.Index, "kind", fi.Kind, "area", H.R(fs.Area), "draft_deg", new[] { Math.Round(fs.MinDraft, 2), Math.Round(fs.MaxDraft, 2) }, "issues", issues);
                row["at"] = H.Arr(fi.Point);
                if (fi.Kind == "planar") row["normal"] = H.Arr(fi.Dir);
                else if (fi.Kind == "cylindrical" || fi.Kind == "conical") { row["axis"] = H.Arr(fi.Dir); row["radius"] = H.R(fi.Radius); }
                if (fs.MinThick < double.MaxValue) row["wall"] = H.D("min_through", Math.Round(fs.MinThick, 3), "max_inscribed", Math.Round(fs.MaxThick, 3));
                problems.Add(row);
            }

            var r = H.D("body", H.SafeName(body) != "" ? H.SafeName(body) : body.JournalIdentifier, "pull", H.Arr(pull), "min_draft_deg", minDraft);
            r["summary"] = H.D(
                "faces", stats.Count,
                "faces_without_enough_draft", nNoDraft,
                "faces_with_undercut", nUnder,
                "faces_crossing_parting", nCross,
                "cavity_side_area", H.R(stats.Values.Sum(f => f.PlusArea)),
                "core_side_area", H.R(stats.Values.Sum(f => f.MinusArea)),
                "no_draft_area", H.R(stats.Values.Sum(f => f.NoDraftArea)),
                "total_area", H.R(totalArea));
            if (doThick && thickSamples.Count > 0)
            {
                r["wall_thickness"] = H.D("min", Math.Round(thickSamples.Min(x => x.Key), 3), "nominal", Math.Round(nominal, 3),
                                          "max", Math.Round(maxThick, 3),
                                          "max_to_nominal", nominal > 0 ? Math.Round(maxThick / nominal, 2) : 0,
                                          "note", "min/nominal: ray through the wall; max: largest inscribed sphere (solid bosses, ribs, junctions)");
                if (minWall > 0) ((Dictionary<string, object>)r["summary"])["faces_too_thin"] = nThin;
                if (maxWall > 0) ((Dictionary<string, object>)r["summary"])["faces_too_thick"] = nThick;
            }
            r["problems"] = problems.Take(limit).ToList();
            if (problems.Count > limit) r["problems_not_listed"] = problems.Count - limit;
            r["verdict"] = nNoDraft + nUnder + nCross + nThin + nThick == 0 ? "moldable in a straight-pull two-plate mold with this pull direction" : "needs changes (see problems)";

            // ------------------------------------------------------------ NX display
            if (P.Bool(p, "show", true))
            {
                try
                {
                    // replace the display from an earlier mold_check
                    var old = new List<Tag>();
                    foreach (NXObject ao in part.AnalysisManager.AnalysisObjects)
                        if (ao.Name == "MCP_DRAFT") old.Add(ao.Tag);
                    foreach (Tag t in old)
                        try { uf.Obj.DeleteObject(t); } catch (Exception) { }
                    var b = part.AnalysisManager.AnalysisObjects.CreateDraftAnalysisBuilder(null);
                    try
                    {
                        b.SelectObject.Add(faces.Cast<DisplayableObject>().ToArray());
                        b.DrawOption = NXOpen.GeometricAnalysis.DraftAnalysisBuilder.DrawDirection.Vector;
                        b.DrawVector = part.Directions.CreateDirection(new Point3d((box[0] + box[3]) / 2, (box[1] + box[4]) / 2, (box[2] + box[5]) / 2), pull, SmartObject.UpdateOption.WithinModeling);
                        b.LimitAnglePositive = minDraft;
                        b.LimitAngleNegative = -minDraft;
                        b.OutputOption = NXOpen.GeometricAnalysis.DraftAnalysisBuilder.SelectOutput.AnalysisObject;
                        b.ShowPartingLine = true;
                        b.SetColorOutsidePositive(new double[] { 0.0, 0.75, 0.0 });   // enough draft toward the pull
                        b.SetColorInsidePositive(new double[] { 0.85, 0.85, 0.0 });   // 0..+min: not enough
                        b.SetColorInsideNegative(new double[] { 1.0, 0.55, 0.0 });    // -min..0: not enough
                        b.SetColorOutsideNegative(new double[] { 0.0, 0.35, 0.9 });   // enough draft away (core side)
                        NXObject da = b.Commit();
                        if (da != null) da.SetName("MCP_DRAFT");
                        try { part.ModelingViews.WorkView.RenderingStyle = View.RenderingStyleType.FaceAnalysis; } catch (Exception) { }
                        r["nx_draft_analysis"] = da != null ? "shown in NX (view style Face Analysis): green = draft toward the pull (cavity side), blue = away from it (core side), yellow/orange = less than min_draft. Object MCP_DRAFT; switch the view back to Shaded when done." : "created";
                    }
                    finally
                    {
                        b.Destroy();
                    }
                }
                catch (Exception e)
                {
                    r["nx_draft_analysis"] = "not shown: " + e.Message;
                }
            }
            r["timing_ms"] = H.D("facets", tFacet, "rays", tRays, "total", sw.ElapsedMilliseconds, "facet_count", nFacets, "ray_count", rays);
            return r;
        }

        /// <summary>Distance from p to the nearest facet, no further than limit.</summary>
        static double NearestFacet(List<Facet> all, double[] p, double limit)
        {
            double best = limit;
            foreach (Facet f in all)
            {
                double dc = Math.Sqrt((p[0] - f.C[0]) * (p[0] - f.C[0]) + (p[1] - f.C[1]) * (p[1] - f.C[1]) + (p[2] - f.C[2]) * (p[2] - f.C[2]));
                if (dc - f.R >= best) continue;
                double d = PointTriangle(p, f.T);
                if (d < best) best = d;
            }
            return best;
        }

        static double PointTriangle(double[] p, double[] t)
        {
            // Ericson, Real-Time Collision Detection 5.1.5
            double ax = t[0], ay = t[1], az = t[2], bx = t[3], by = t[4], bz = t[5], cx = t[6], cy = t[7], cz = t[8];
            double abx = bx - ax, aby = by - ay, abz = bz - az, acx = cx - ax, acy = cy - ay, acz = cz - az;
            double apx = p[0] - ax, apy = p[1] - ay, apz = p[2] - az;
            double d1 = abx * apx + aby * apy + abz * apz, d2 = acx * apx + acy * apy + acz * apz;
            double qx, qy, qz;
            if (d1 <= 0 && d2 <= 0) { qx = ax; qy = ay; qz = az; }
            else
            {
                double bpx = p[0] - bx, bpy = p[1] - by, bpz = p[2] - bz;
                double d3 = abx * bpx + aby * bpy + abz * bpz, d4 = acx * bpx + acy * bpy + acz * bpz;
                double cpx = p[0] - cx, cpy = p[1] - cy, cpz = p[2] - cz;
                double d5 = abx * cpx + aby * cpy + abz * cpz, d6 = acx * cpx + acy * cpy + acz * cpz;
                double vc = d1 * d4 - d3 * d2, vb = d5 * d2 - d1 * d6, va = d3 * d6 - d5 * d4;
                if (d3 >= 0 && d4 <= d3) { qx = bx; qy = by; qz = bz; }
                else if (d6 >= 0 && d5 <= d6) { qx = cx; qy = cy; qz = cz; }
                else if (vc <= 0 && d1 >= 0 && d3 <= 0) { double v = d1 / (d1 - d3); qx = ax + v * abx; qy = ay + v * aby; qz = az + v * abz; }
                else if (vb <= 0 && d2 >= 0 && d6 <= 0) { double w = d2 / (d2 - d6); qx = ax + w * acx; qy = ay + w * acy; qz = az + w * acz; }
                else if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
                {
                    double w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                    qx = bx + w * (cx - bx); qy = by + w * (cy - by); qz = bz + w * (cz - bz);
                }
                else
                {
                    double den = 1 / (va + vb + vc), v = vb * den, w = vc * den;
                    qx = ax + abx * v + acx * w; qy = ay + aby * v + acy * w; qz = az + abz * v + acz * w;
                }
            }
            return Math.Sqrt((p[0] - qx) * (p[0] - qx) + (p[1] - qy) * (p[1] - qy) + (p[2] - qz) * (p[2] - qz));
        }

        static double MinAbsDraft(FaceStat fs)
        {
            return fs.Facets.Count == 0 ? 0 : fs.Facets.Min(f => Math.Abs(f.Draft));
        }

        static string Pct(double f) { return Math.Round(f * 100, 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%"; }
    }
}
