// Shared helpers for ops and nx_execute snippets (class H). C# 5 syntax only.
// Edited live: nx_reload recompiles this folder without restarting NX.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;
using NxMcp;

namespace NxMcpOps
{
    /// <summary>A right-handed planar frame: O origin, X/Y in-plane axes, Z normal.</summary>
    public sealed class PlaneFrame
    {
        public Point3d O;
        public Vector3d X, Y, Z;
        public string Name;
        public Face Face;            // set when the plane comes from a planar face

        public Point3d At(double u, double v) { return At(u, v, 0); }

        public Point3d At(double u, double v, double w)
        {
            return new Point3d(O.X + u * X.X + v * Y.X + w * Z.X,
                               O.Y + u * X.Y + v * Y.Y + w * Z.Y,
                               O.Z + u * X.Z + v * Y.Z + w * Z.Z);
        }

        public Dictionary<string, object> ToDict()
        {
            var d = new Dictionary<string, object>();
            d["origin"] = H.Arr(O);
            d["u_axis"] = H.Arr(X);
            d["v_axis"] = H.Arr(Y);
            d["normal"] = H.Arr(Z);
            return d;
        }
    }

    public sealed class EdgeInfo
    {
        public int Index;
        public Edge Edge;
        public string Kind;          // linear, circular, elliptical, spline, other
        public Point3d A, B, Mid;
        public Vector3d Dir;         // linear: unit direction
        public double Length;
        public double Radius;        // circular
        public Point3d Center;       // circular
        public Vector3d Axis;        // circular: normal of the circle plane
        public double[] Box;         // xmin,ymin,zmin,xmax,ymax,zmax of the vertices+mid
    }

    public sealed class FaceInfo
    {
        public int Index;
        public Face Face;
        public string Kind;          // planar, cylindrical, conical, spherical, toroidal, bspline, other
        public Point3d Point;
        public Vector3d Dir;         // planar: outward normal; cyl/cone: axis
        public double Radius;
        public double[] Box;
        public double Area = -1;
    }

    public static class H
    {
        public const double Tol = 1e-3;

        // ------------------------------------------------------------------ basics

        public static Session S { get { return Session.GetSession(); } }
        public static UFSession UF { get { return UFSession.GetUFSession(); } }

        public static Part Work()
        {
            Part p = Session.GetSession().Parts.Work;
            if (p == null)
                throw new OpError("NO_WORK_PART", "No work part is open.", "Create one with nx_new_part or open one with nx_open_part.");
            return p;
        }

        public static string Units(Part p)
        {
            return p.PartUnits == BasePart.Units.Inches ? "inch" : "mm";
        }

        public static string F(double d) { return P.Fmt(d); }

        public static double[] Arr(Point3d p) { return new[] { R(p.X), R(p.Y), R(p.Z) }; }
        public static double[] Arr(Vector3d v) { return new[] { R(v.X), R(v.Y), R(v.Z) }; }
        public static double R(double d) { return Math.Round(d, 6); }
        public static double[] R(double[] a) { return a.Select(x => Math.Round(x, 6)).ToArray(); }

        public static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        public static string ResolvePath(Ctx c, string path, string ext)
        {
            if (string.IsNullOrEmpty(path)) throw new OpError("BAD_PARAMS", "path is required.");
            path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            if (!Path.IsPathRooted(path)) path = Path.Combine(c.DefaultDir, path);
            if (ext != null && Path.GetExtension(path) == "") path += ext;
            return Path.GetFullPath(path);
        }

        // ------------------------------------------------------------------ vectors

        public static Vector3d V(double x, double y, double z) { return new Vector3d(x, y, z); }
        public static Point3d Pt(double x, double y, double z) { return new Point3d(x, y, z); }
        public static Vector3d Sub(Point3d a, Point3d b) { return new Vector3d(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Point3d Add(Point3d a, Vector3d v, double s) { return new Point3d(a.X + v.X * s, a.Y + v.Y * s, a.Z + v.Z * s); }
        public static double Dot(Vector3d a, Vector3d b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
        public static Vector3d Cross(Vector3d a, Vector3d b) { return new Vector3d(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X); }
        public static double Len(Vector3d a) { return Math.Sqrt(Dot(a, a)); }
        public static Vector3d Scale(Vector3d a, double s) { return new Vector3d(a.X * s, a.Y * s, a.Z * s); }
        public static Vector3d Neg(Vector3d a) { return new Vector3d(-a.X, -a.Y, -a.Z); }
        public static double Dist(Point3d a, Point3d b) { return Len(Sub(a, b)); }

        public static Vector3d Unit(Vector3d a)
        {
            double l = Len(a);
            if (l < 1e-12) throw new OpError("BAD_PARAMS", "Zero-length direction.");
            return Scale(a, 1.0 / l);
        }

        public static bool Parallel(Vector3d a, Vector3d b, double angTolDeg)
        {
            double c = Math.Abs(Dot(Unit(a), Unit(b)));
            return c >= Math.Cos(angTolDeg * Math.PI / 180.0);
        }

        public static bool SameDir(Vector3d a, Vector3d b, double angTolDeg)
        {
            return Dot(Unit(a), Unit(b)) >= Math.Cos(angTolDeg * Math.PI / 180.0);
        }

        /// <summary>"X", "-Z", "+Y" or [x,y,z].</summary>
        public static Vector3d Dir(object spec, string what)
        {
            if (spec == null) throw new OpError("BAD_PARAMS", what + " is required.");
            string s = spec as string;
            if (s != null)
            {
                s = s.Trim().ToUpperInvariant();
                double sign = 1;
                if (s.StartsWith("-")) { sign = -1; s = s.Substring(1); }
                else if (s.StartsWith("+")) s = s.Substring(1);
                if (s == "X") return V(sign, 0, 0);
                if (s == "Y") return V(0, sign, 0);
                if (s == "Z") return V(0, 0, sign);
                throw new OpError("BAD_PARAMS", what + ": use \"X\", \"-Y\", \"+Z\" or [x, y, z].");
            }
            double[] a = P.Vec(spec, 3, what);
            return Unit(V(a[0], a[1], a[2]));
        }

        public static Point3d Point(object spec, string what)
        {
            double[] a = P.Vec(spec, 3, what);
            return Pt(a[0], a[1], a[2]);
        }

        /// <summary>Any unit vector perpendicular to n, preferring world X, then world Y.</summary>
        public static Vector3d Perp(Vector3d n)
        {
            n = Unit(n);
            Vector3d refv = Math.Abs(n.X) < 0.9 ? V(1, 0, 0) : V(0, 1, 0);
            return Unit(Sub3(refv, Scale(n, Dot(refv, n))));
        }

        private static Vector3d Sub3(Vector3d a, Vector3d b) { return V(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }

        // ------------------------------------------------------------------ planes / frames

        /// <summary>
        /// Plane spec: "XY" | "XZ" | "YZ" | {"plane":"XY","offset":5} |
        /// {"origin":[..],"normal":[..],"u_axis":[..]} | {"face": face-spec, "body": ...}.
        /// 2D coordinates: XY -> (u=X, v=Y, normal +Z); XZ -> (u=X, v=Z, normal -Y);
        /// YZ -> (u=Y, v=Z, normal +X). "offset" is the plane's coordinate on the missing axis
        /// (XY: z, XZ: y, YZ: x).
        /// </summary>
        public static PlaneFrame Plane(Ctx c, object spec)
        {
            if (spec == null) spec = "XY";
            string s = spec as string;
            var d = spec as Dictionary<string, object>;
            double offset = 0;
            if (d != null && P.Has(d, "plane"))
            {
                s = P.Str(d, "plane");
                offset = P.Num(d, "offset", 0);
            }
            if (s != null)
            {
                var f = new PlaneFrame();
                switch (s.Trim().ToUpperInvariant())
                {
                    case "XY": f.X = V(1, 0, 0); f.Y = V(0, 1, 0); f.Z = V(0, 0, 1); f.O = Pt(0, 0, offset); break;
                    case "XZ": f.X = V(1, 0, 0); f.Y = V(0, 0, 1); f.Z = V(0, -1, 0); f.O = Pt(0, offset, 0); break;
                    case "YZ": f.X = V(0, 1, 0); f.Y = V(0, 0, 1); f.Z = V(1, 0, 0); f.O = Pt(offset, 0, 0); break;
                    default: throw new OpError("BAD_PARAMS", "Unknown plane '" + s + "'. Use XY, XZ, YZ or an origin/normal spec.");
                }
                f.Name = s.ToUpperInvariant();
                return f;
            }
            if (d == null) throw new OpError("BAD_PARAMS", "plane must be \"XY\"/\"XZ\"/\"YZ\" or an object.");
            if (P.Has(d, "face"))
            {
                Body b = Body(c, P.Get(d, "body"));
                List<FaceInfo> faces = SelectFaces(b, P.Get(d, "face"));
                if (faces.Count != 1)
                    throw new OpError("BAD_SELECTION", "Face spec for the plane matched " + faces.Count + " faces; it must match exactly 1.");
                FaceInfo fi = faces[0];
                if (fi.Kind != "planar") throw new OpError("BAD_SELECTION", "The sketch face must be planar, got " + fi.Kind + ".");
                var f = new PlaneFrame { Z = Unit(fi.Dir) };
                f.X = P.Has(d, "u_axis") ? Unit(Dir(P.Get(d, "u_axis"), "u_axis")) : Perp(f.Z);
                f.Y = Cross(f.Z, f.X);
                f.O = P.Has(d, "origin") ? Point(P.Get(d, "origin"), "origin") : ProjectToPlane(Pt(0, 0, 0), fi.Point, f.Z);
                f.Name = "face";
                f.Face = fi.Face;
                return f;
            }
            {
                var f = new PlaneFrame();
                f.O = P.Has(d, "origin") ? Point(P.Get(d, "origin"), "origin") : Pt(0, 0, 0);
                f.Z = Dir(P.Get(d, "normal"), "normal");
                f.X = P.Has(d, "u_axis") ? Unit(Dir(P.Get(d, "u_axis"), "u_axis")) : Perp(f.Z);
                if (!P.Has(d, "u_axis") && P.Has(d, "x_axis")) f.X = Unit(Dir(P.Get(d, "x_axis"), "x_axis"));
                // make X exactly perpendicular to Z
                f.X = Unit(Sub3(f.X, Scale(f.Z, Dot(f.X, f.Z))));
                f.Y = Cross(f.Z, f.X);
                f.Name = "custom";
                return f;
            }
        }

        /// <summary>An axis from Point and Direction objects. Axes.CreateAxis(Point3d, Vector3d, ...)
        /// crashes RevolveBuilder.CommitFeature in NX2506 (memory access violation).</summary>
        public static Axis Axis(Part part, Point3d o, Vector3d v)
        {
            NXOpen.Point pt = part.Points.CreatePoint(o);
            Direction d = part.Directions.CreateDirection(o, v, SmartObject.UpdateOption.WithinModeling);
            return part.Axes.CreateAxis(pt, d, SmartObject.UpdateOption.WithinModeling);
        }

        public static Point3d ProjectToPlane(Point3d p, Point3d o, Vector3d n)
        {
            n = Unit(n);
            double t = Dot(Sub(p, o), n);
            return Add(p, n, -t);
        }

        // ------------------------------------------------------------------ resolving objects

        public static List<Body> Solids(Part part)
        {
            return part.Bodies.ToArray().Where(b => b.IsSolidBody).ToList();
        }

        public static string BodyLabel(Body b)
        {
            string n = "";
            try { n = b.Name; } catch (Exception) { }
            string id = "";
            try { id = b.JournalIdentifier; } catch (Exception) { }
            return string.IsNullOrEmpty(n) ? id : n + " (" + id + ")";
        }

        public static string FeatureLabel(Feature f)
        {
            string n = "";
            try { n = f.Name; } catch (Exception) { }
            string dn = "";
            try { dn = f.GetFeatureName(); } catch (Exception) { dn = f.JournalIdentifier; }
            return string.IsNullOrEmpty(n) ? dn : n + " = " + dn;
        }

        public static NXObject ByTag(object spec)
        {
            long t;
            string s = spec as string;
            if (P.IsNumber(spec)) t = (long)P.ToDouble(spec);
            else if (s != null && s.StartsWith("#") && long.TryParse(s.Substring(1), out t)) { }
            else return null;
            try
            {
                return NXOpen.Utilities.NXObjectManager.Get((Tag)(uint)t) as NXObject;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Feature by custom name, display name ("Extrude (3)"), journal id ("EXTRUDE(3)") or tag ("#1234").
        /// </summary>
        public static Feature Feature(Ctx c, object spec)
        {
            if (spec == null) throw new OpError("BAD_PARAMS", "feature is required.");
            var byTag = ByTag(spec) as Feature;
            if (byTag != null) return byTag;
            string s = (spec + "").Trim();
            Part part = Work();
            Feature[] all = part.Features.ToArray();
            foreach (Feature f in all) if (string.Equals(SafeName(f), s, StringComparison.OrdinalIgnoreCase)) return f;
            foreach (Feature f in all) if (string.Equals(SafeDisplayName(f), s, StringComparison.OrdinalIgnoreCase)) return f;
            foreach (Feature f in all) if (string.Equals(f.JournalIdentifier, s, StringComparison.OrdinalIgnoreCase)) return f;
            string squashed = s.Replace(" ", "").ToUpperInvariant();
            foreach (Feature f in all) if (SafeDisplayName(f).Replace(" ", "").ToUpperInvariant() == squashed) return f;
            throw new OpError("NOT_FOUND", "No feature '" + s + "'.", "nx_model_info lists the features.");
        }

        public static string SafeName(NXObject o)
        {
            try { return o.Name ?? ""; } catch (Exception) { return ""; }
        }

        public static string SafeDisplayName(Feature f)
        {
            try { return f.GetFeatureName() ?? ""; } catch (Exception) { return ""; }
        }

        public static List<Feature> Features(Ctx c, object spec)
        {
            IList l = P.AsList(spec);
            if (l == null || l.Count == 0) throw new OpError("BAD_PARAMS", "features is required.");
            return l.Cast<object>().Select(x => Feature(c, x)).ToList();
        }

        /// <summary>
        /// Body by: null (the only solid), body name, journal id ("EXTRUDE(3)" body id), tag ("#123"),
        /// or a feature reference (its first body, or the body that now contains it).
        /// </summary>
        public static Body Body(Ctx c, object spec)
        {
            Part part = Work();
            List<Body> solids = Solids(part);
            if (spec == null || (spec is string && ((string)spec).Trim() == ""))
            {
                if (solids.Count == 1) return solids[0];
                if (solids.Count == 0) throw new OpError("NO_BODY", "The work part has no solid body.");
                throw new OpError("AMBIGUOUS_BODY", "The part has " + solids.Count + " solid bodies; name one.",
                    "Bodies: " + string.Join(", ", solids.Select(BodyLabel)));
            }
            var byTag = ByTag(spec) as Body;
            if (byTag != null) return byTag;
            string s = (spec + "").Trim();
            Body[] all = part.Bodies.ToArray();
            foreach (Body b in all) if (string.Equals(SafeName(b), s, StringComparison.OrdinalIgnoreCase)) return b;
            foreach (Body b in all) if (string.Equals(b.JournalIdentifier, s, StringComparison.OrdinalIgnoreCase)) return b;
            Feature f = null;
            try { f = Feature(c, s); } catch (OpError) { }
            if (f != null)
            {
                Body[] fb = null;
                try { fb = ((BodyFeature)f).GetBodies(); } catch (Exception) { }
                if (fb == null || fb.Length == 0)
                {
                    try { fb = f.GetBodies(); } catch (Exception) { }
                }
                if (fb != null && fb.Length > 0) return fb[0];
                throw new OpError("NOT_FOUND", "Feature '" + s + "' has no body of its own (it may have been united into another).");
            }
            throw new OpError("NOT_FOUND", "No body '" + s + "'.", "Bodies: " + string.Join(", ", all.Select(BodyLabel)));
        }

        public static List<Body> Bodies(Ctx c, object spec)
        {
            if (spec == null) return Solids(Work());
            IList l = P.AsList(spec);
            return l.Cast<object>().Select(x => Body(c, x)).ToList();
        }

        public static Sketch Sketch(Ctx c, object spec)
        {
            if (spec == null) throw new OpError("BAD_PARAMS", "sketch is required.");
            var byTag = ByTag(spec);
            if (byTag is Sketch) return (Sketch)byTag;
            if (byTag is SketchFeature) return ((SketchFeature)byTag).Sketch;
            string s = (spec + "").Trim();
            Part part = Work();
            foreach (Sketch k in part.Sketches.ToArray())
            {
                if (string.Equals(SafeName(k), s, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(k.JournalIdentifier, s, StringComparison.OrdinalIgnoreCase))
                    return k;
                try
                {
                    Feature kf = k.Feature;
                    if (kf != null && (string.Equals(SafeName(kf), s, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(SafeDisplayName(kf), s, StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(kf.JournalIdentifier, s, StringComparison.OrdinalIgnoreCase)))
                        return k;
                }
                catch (Exception) { }
            }
            throw new OpError("NOT_FOUND", "No sketch '" + s + "'.");
        }

        // ------------------------------------------------------------------ geometry queries

        public static double[] BBox(TaggedObject o)
        {
            var box = new double[6];
            UF.Modl.AskBoundingBox(o.Tag, box);
            return box;
        }

        public static EdgeInfo Describe(Edge e, int index)
        {
            var ei = new EdgeInfo { Index = index, Edge = e };
            Point3d a, b;
            e.GetVertices(out a, out b);
            ei.A = a;
            ei.B = b;
            try { ei.Length = e.GetLength(); } catch (Exception) { }
            Edge.EdgeType t = e.SolidEdgeType;
            ei.Kind = t == Edge.EdgeType.Linear ? "linear" : t == Edge.EdgeType.Circular ? "circular" :
                      t == Edge.EdgeType.Elliptical ? "elliptical" : t == Edge.EdgeType.Spline ? "spline" : "other";
            var pt = new double[3];
            var tan = new double[3];
            var pn = new double[3];
            var bn = new double[3];
            double torsion, rad;
            try
            {
                UF.Modl.AskCurveProps(e.Tag, 0.5, pt, tan, pn, bn, out torsion, out rad);
                ei.Mid = Pt(pt[0], pt[1], pt[2]);
                if (ei.Kind == "circular")
                {
                    ei.Radius = rad;
                    ei.Center = Pt(pt[0] + pn[0] * rad, pt[1] + pn[1] * rad, pt[2] + pn[2] * rad);
                    ei.Axis = Unit(V(bn[0], bn[1], bn[2]));
                }
            }
            catch (Exception)
            {
                ei.Mid = Pt((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2);
            }
            if (ei.Kind == "linear" && Dist(a, b) > 1e-9) ei.Dir = Unit(Sub(b, a));
            var pts = new List<Point3d> { a, b, ei.Mid };
            if (ei.Kind == "circular")
            {
                // full extent of the circle (or arc): sample it
                pts.Clear();
                for (int i = 0; i <= 16; i++)
                {
                    try
                    {
                        UF.Modl.AskCurveProps(e.Tag, i / 16.0, pt, tan, pn, bn, out torsion, out rad);
                        pts.Add(Pt(pt[0], pt[1], pt[2]));
                    }
                    catch (Exception) { }
                }
                if (pts.Count == 0) pts.AddRange(new[] { a, b, ei.Mid });
            }
            ei.Box = new[] { pts.Min(p => p.X), pts.Min(p => p.Y), pts.Min(p => p.Z), pts.Max(p => p.X), pts.Max(p => p.Y), pts.Max(p => p.Z) };
            return ei;
        }

        public static FaceInfo Describe(Face f, int index)
        {
            var fi = new FaceInfo { Index = index, Face = f };
            int type, normDir;
            var point = new double[3];
            var dir = new double[3];
            var box = new double[6];
            double radius, radData;
            UF.Modl.AskFaceData(f.Tag, out type, point, dir, box, out radius, out radData, out normDir);
            fi.Point = Pt(point[0], point[1], point[2]);
            fi.Dir = V(dir[0], dir[1], dir[2]);
            fi.Radius = radius;
            fi.Box = box;
            switch (type)
            {
                case 22: fi.Kind = "planar"; break;
                case 16: fi.Kind = "cylindrical"; break;
                case 17: fi.Kind = "conical"; break;
                case 18: fi.Kind = "spherical"; break;
                case 19: fi.Kind = "toroidal"; break;
                case 20: fi.Kind = "revolved"; break;
                case 21: fi.Kind = "extruded"; break;
                case 23: fi.Kind = "bspline"; break;
                case 24: fi.Kind = "offset"; break;
                case 25: fi.Kind = "blend"; break;
                default: fi.Kind = "other(" + type + ")"; break;
            }
            if (fi.Kind == "planar")
            {
                // AskFaceData already gives the face's outward normal for planes (normDir is the sense
                // relative to the underlying surface, not a correction). Verify by containment.
                try
                {
                    Body b = f.GetBody();
                    double s = Math.Max(1e-4, Math.Abs(box[3] - box[0]) + Math.Abs(box[4] - box[1]) + Math.Abs(box[5] - box[2])) * 1e-4;
                    double[] uvmm = new double[4];
                    UF.Modl.AskFaceUvMinmax(f.Tag, uvmm);
                    double[] mid = new double[3], u1 = new double[3], v1 = new double[3], u2 = new double[3], v2 = new double[3], n = new double[3], rr = new double[2];
                    UF.Modl.AskFaceProps(f.Tag, new[] { (uvmm[0] + uvmm[1]) / 2, (uvmm[2] + uvmm[3]) / 2 }, mid, u1, v1, u2, v2, n, rr);
                    int cont;
                    UF.Modl.AskPointContainment(new[] { mid[0] + dir[0] * s, mid[1] + dir[1] * s, mid[2] + dir[2] * s }, b.Tag, out cont);
                    if (cont == 1) fi.Dir = Neg(fi.Dir);      // 1 = inside: the vector points into the material
                }
                catch (Exception) { }
            }
            return fi;
        }

        public static Dictionary<string, object> EdgeDict(EdgeInfo e)
        {
            var d = D("i", e.Index, "kind", e.Kind, "length", R(e.Length), "mid", Arr(e.Mid));
            if (e.Kind == "linear")
            {
                d["from"] = Arr(e.A);
                d["to"] = Arr(e.B);
                d["dir"] = Arr(e.Dir);
            }
            if (e.Kind == "circular")
            {
                d["radius"] = R(e.Radius);
                d["center"] = Arr(e.Center);
                d["axis"] = Arr(e.Axis);
                d["closed"] = Dist(e.A, e.B) < 1e-6;
            }
            return d;
        }

        public static Dictionary<string, object> FaceDict(FaceInfo f)
        {
            var d = D("i", f.Index, "kind", f.Kind);
            if (f.Kind == "planar")
            {
                d["normal"] = Arr(f.Dir);
                d["point"] = Arr(f.Point);
            }
            else if (f.Kind == "cylindrical" || f.Kind == "conical" || f.Kind == "revolved")
            {
                d["axis"] = Arr(f.Dir);
                d["axis_point"] = Arr(f.Point);
                d["radius"] = R(f.Radius);
            }
            else if (f.Kind == "spherical" || f.Kind == "toroidal")
            {
                d["center"] = Arr(f.Point);
                d["radius"] = R(f.Radius);
            }
            d["box"] = R(f.Box);
            if (f.Area >= 0) d["area"] = R(f.Area);
            return d;
        }

        // ------------------------------------------------------------------ geometric selection

        private static bool InRange(double v, object spec, double tol)
        {
            if (spec == null) return true;
            IList l = spec as IList;
            if (l != null && l.Count == 2) return v >= P.ToDouble(l[0]) - tol && v <= P.ToDouble(l[1]) + tol;
            return Math.Abs(v - P.ToDouble(spec)) <= tol;
        }

        /// <summary>Coordinate filters "x"/"y"/"z": a number means the whole item lies at that
        /// coordinate; [min, max] means it lies inside that range.</summary>
        private static bool CoordOk(double[] box, Dictionary<string, object> spec, double tol)
        {
            string[] keys = { "x", "y", "z" };
            for (int i = 0; i < 3; i++)
            {
                if (!P.Has(spec, keys[i])) continue;
                object s = spec[keys[i]];
                if (!InRange(box[i], s, tol) || !InRange(box[i + 3], s, tol)) return false;
            }
            return true;
        }

        private static Dictionary<string, object> SpecDict(object spec)
        {
            if (spec == null) return new Dictionary<string, object>();
            var d = spec as Dictionary<string, object>;
            if (d != null) return d;
            string s = spec as string;
            if (s != null && s.Trim().ToLowerInvariant() == "all") return D("all", true);
            IList l = spec as IList;
            if (l != null) return D("indices", l);
            if (P.IsNumber(spec)) return D("indices", new object[] { spec });
            throw new OpError("BAD_PARAMS", "Selection spec must be an object, a list of indices or \"all\".");
        }

        private static IEnumerable<T> Extreme<T>(List<T> items, Func<T, double> key, string which, double tol)
        {
            if (items.Count == 0 || string.IsNullOrEmpty(which)) return items;
            double best = which == "max" ? items.Max(key) : items.Min(key);
            return items.Where(x => Math.Abs(key(x) - best) <= Math.Max(tol, 1e-6));
        }

        /// <summary>
        /// Face spec (all keys optional, combined with AND):
        ///  kind: planar|cylindrical|conical|spherical|toroidal|bspline; normal: "+Z"|[..] (planar, outward);
        ///  axis: "Z"|[..] (cyl/cone axis parallel); radius: r | [min,max]; x/y/z: coord or [min,max] (face box);
        ///  which: "max"|"min" with along: "Z"|[..] (default: normal) to keep only the extreme faces;
        ///  near: [x,y,z] (closest face(s), count: n); indices: [..]; all: true; tol; angle_tol (deg).
        /// </summary>
        public static List<FaceInfo> SelectFaces(Body b, object specObj)
        {
            Dictionary<string, object> spec = SpecDict(specObj);
            double tol = P.Num(spec, "tol", Tol);
            double at = P.Num(spec, "angle_tol", 0.5);
            Face[] faces = b.GetFaces();
            var all = new List<FaceInfo>();
            for (int i = 0; i < faces.Length; i++) all.Add(Describe(faces[i], i));
            IEnumerable<FaceInfo> q = all;
            if (P.Has(spec, "indices"))
            {
                var idx = new HashSet<int>(P.List(spec, "indices").Cast<object>().Select(x => (int)P.ToDouble(x)));
                q = q.Where(f => idx.Contains(f.Index));
            }
            string kind = P.Str(spec, "kind", P.Str(spec, "type"));
            if (kind != null)
            {
                kind = kind.ToLowerInvariant();
                q = q.Where(f => f.Kind.StartsWith(kind.Substring(0, Math.Min(4, kind.Length))));
            }
            if (P.Has(spec, "normal"))
            {
                Vector3d n = Dir(spec["normal"], "normal");
                q = q.Where(f => f.Kind == "planar" && SameDir(f.Dir, n, at));
            }
            if (P.Has(spec, "axis"))
            {
                Vector3d ax = Dir(spec["axis"], "axis");
                q = q.Where(f => (f.Kind == "cylindrical" || f.Kind == "conical" || f.Kind == "revolved") && Parallel(f.Dir, ax, at));
            }
            if (P.Has(spec, "radius")) q = q.Where(f => f.Kind != "planar" && InRange(f.Radius, spec["radius"], tol));
            q = q.Where(f => CoordOk(f.Box, spec, tol));
            List<FaceInfo> list = q.ToList();
            string which = P.Str(spec, "which");
            if (which != null)
            {
                Vector3d along;
                if (P.Has(spec, "along")) along = Dir(spec["along"], "along");
                else if (P.Has(spec, "normal")) along = Dir(spec["normal"], "normal");
                else throw new OpError("BAD_PARAMS", "\"which\" needs \"along\" (or \"normal\").");
                list = Extreme(list, f => Dot(V(f.Point.X, f.Point.Y, f.Point.Z), along) +
                                          (f.Kind == "planar" ? 0 : 0), which.ToLowerInvariant(), tol).ToList();
                if (list.Any(f => f.Kind != "planar"))
                {
                    // non-planar faces: use the face box extreme along the axis
                    Func<FaceInfo, double> key = f => Dot(V((f.Box[0] + f.Box[3]) / 2, (f.Box[1] + f.Box[4]) / 2, (f.Box[2] + f.Box[5]) / 2), along);
                    list = Extreme(q.ToList(), key, which.ToLowerInvariant(), tol).ToList();
                }
            }
            if (P.Has(spec, "near"))
            {
                Point3d p = Point(spec["near"], "near");
                int count = P.Int(spec, "count", 1);
                list = list.OrderBy(f => DistToBox(p, f.Box)).Take(count).ToList();
            }
            return list;
        }

        private static double DistToBox(Point3d p, double[] box)
        {
            double dx = Math.Max(Math.Max(box[0] - p.X, 0), p.X - box[3]);
            double dy = Math.Max(Math.Max(box[1] - p.Y, 0), p.Y - box[4]);
            double dz = Math.Max(Math.Max(box[2] - p.Z, 0), p.Z - box[5]);
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        /// <summary>
        /// Edge spec (AND): kind: linear|circular|...; parallel: "Z"|[..] (linear edges);
        ///  axis: "Z"|[..] (circular edges whose circle axis is parallel); radius: r|[min,max];
        ///  center: [x,y,z] (circular edges centred there, tol); x/y/z: coord or [min,max] (whole edge);
        ///  face: face-spec (only edges of the faces it selects); faces: [spec, spec] (edges shared by
        ///  a face of each); length: l|[min,max]; near: [x,y,z] (closest by midpoint, count: n);
        ///  indices: [..]; all: true; tol; angle_tol.
        /// </summary>
        public static List<EdgeInfo> SelectEdges(Body b, object specObj)
        {
            Dictionary<string, object> spec = SpecDict(specObj);
            double tol = P.Num(spec, "tol", Tol);
            double at = P.Num(spec, "angle_tol", 0.5);
            Edge[] edges = b.GetEdges();
            var all = new List<EdgeInfo>();
            for (int i = 0; i < edges.Length; i++) all.Add(Describe(edges[i], i));
            IEnumerable<EdgeInfo> q = all;
            if (P.Has(spec, "indices"))
            {
                var idx = new HashSet<int>(P.List(spec, "indices").Cast<object>().Select(x => (int)P.ToDouble(x)));
                q = q.Where(e => idx.Contains(e.Index));
            }
            string kind = P.Str(spec, "kind", P.Str(spec, "type"));
            if (kind != null) q = q.Where(e => e.Kind == kind.ToLowerInvariant());
            if (P.Has(spec, "parallel"))
            {
                Vector3d d = Dir(spec["parallel"], "parallel");
                q = q.Where(e => e.Kind == "linear" && Parallel(e.Dir, d, at));
            }
            if (P.Has(spec, "axis"))
            {
                Vector3d d = Dir(spec["axis"], "axis");
                q = q.Where(e => e.Kind == "circular" && Parallel(e.Axis, d, at));
            }
            if (P.Has(spec, "radius")) q = q.Where(e => e.Kind == "circular" && InRange(e.Radius, spec["radius"], tol));
            if (P.Has(spec, "length")) q = q.Where(e => InRange(e.Length, spec["length"], tol));
            if (P.Has(spec, "center"))
            {
                Point3d cpt = Point(spec["center"], "center");
                q = q.Where(e => e.Kind == "circular" && Dist(e.Center, cpt) <= Math.Max(tol, 1e-3));
            }
            q = q.Where(e => CoordOk(e.Box, spec, tol));
            if (P.Has(spec, "face"))
            {
                var tags = new HashSet<Tag>();
                foreach (FaceInfo f in SelectFaces(b, spec["face"])) foreach (Edge e in f.Face.GetEdges()) tags.Add(e.Tag);
                q = q.Where(e => tags.Contains(e.Edge.Tag));
            }
            if (P.Has(spec, "faces"))
            {
                IList pair = P.List(spec, "faces");
                if (pair.Count != 2) throw new OpError("BAD_PARAMS", "faces must be [face-spec, face-spec].");
                var t1 = new HashSet<Tag>();
                var t2 = new HashSet<Tag>();
                foreach (FaceInfo f in SelectFaces(b, pair[0])) foreach (Edge e in f.Face.GetEdges()) t1.Add(e.Tag);
                foreach (FaceInfo f in SelectFaces(b, pair[1])) foreach (Edge e in f.Face.GetEdges()) t2.Add(e.Tag);
                q = q.Where(e => t1.Contains(e.Edge.Tag) && t2.Contains(e.Edge.Tag));
            }
            List<EdgeInfo> list = q.ToList();
            if (P.Has(spec, "near"))
            {
                Point3d p = Point(spec["near"], "near");
                int count = P.Int(spec, "count", 1);
                list = list.OrderBy(e => Math.Min(Dist(p, e.Mid), DistToBox(p, e.Box))).Take(count).ToList();
            }
            return list;
        }

        /// <summary>Edges from {"body": .., ...edge-spec} or a list of such specs (union).</summary>
        public static List<Edge> Edges(Ctx c, object specs, object defaultBody)
        {
            var result = new List<Edge>();
            var seen = new HashSet<Tag>();
            IList list = specs as IList;
            if (list == null || specs is string) list = new object[] { specs };
            foreach (object one in list)
            {
                var d = one as Dictionary<string, object>;
                Body b = Body(c, d != null && P.Has(d, "body") ? d["body"] : defaultBody);
                foreach (EdgeInfo e in SelectEdges(b, one))
                {
                    if (seen.Add(e.Edge.Tag)) result.Add(e.Edge);
                }
            }
            if (result.Count == 0)
                throw new OpError("EMPTY_SELECTION", "The edge spec matched no edges.", "Check it with nx_describe_body (edges).");
            return result;
        }

        public static List<Face> Faces(Ctx c, object specs, object defaultBody)
        {
            var result = new List<Face>();
            var seen = new HashSet<Tag>();
            IList list = specs as IList;
            if (list == null || specs is string || (list.Count > 0 && P.IsNumber(list[0]))) list = new object[] { specs };
            foreach (object one in list)
            {
                var d = one as Dictionary<string, object>;
                Body b = Body(c, d != null && P.Has(d, "body") ? d["body"] : defaultBody);
                foreach (FaceInfo f in SelectFaces(b, one))
                {
                    if (seen.Add(f.Face.Tag)) result.Add(f.Face);
                }
            }
            if (result.Count == 0)
                throw new OpError("EMPTY_SELECTION", "The face spec matched no faces.", "Check it with nx_describe_body (faces).");
            return result;
        }

        public static ScCollector EdgeCollector(Part part, IEnumerable<Edge> edges)
        {
            ScCollector col = part.ScCollectors.CreateCollector();
            col.ReplaceRules(new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleEdgeDumb(edges.ToArray()) }, false);
            return col;
        }

        public static ScCollector FaceCollector(Part part, IEnumerable<Face> faces)
        {
            ScCollector col = part.ScCollectors.CreateCollector();
            col.ReplaceRules(new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleFaceDumb(faces.ToArray()) }, false);
            return col;
        }

        public static ScCollector BodyCollector(Part part, IEnumerable<Body> bodies)
        {
            ScCollector col = part.ScCollectors.CreateCollector();
            col.ReplaceRules(new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleBodyDumb(bodies.ToArray(), true) }, false);
            return col;
        }

        // ------------------------------------------------------------------ mass properties

        public static Unit[] MassUnits(Part part)
        {
            bool inch = part.PartUnits == BasePart.Units.Inches;
            var u = new Unit[5];
            u[0] = part.UnitCollection.FindObject(inch ? "SquareInch" : "SquareMilliMeter");
            u[1] = part.UnitCollection.FindObject(inch ? "CubicInch" : "CubicMilliMeter");
            u[2] = part.UnitCollection.FindObject(inch ? "PoundMass" : "Kilogram");
            u[3] = part.UnitCollection.FindObject(inch ? "Inch" : "MilliMeter");
            u[4] = part.UnitCollection.FindObject(inch ? "PoundForce" : "Newton");
            return u;
        }

        /// <summary>volume, area, centroid of solids in part units.</summary>
        public static Dictionary<string, object> MassProps(Part part, IList<Body> bodies)
        {
            var d = new Dictionary<string, object>();
            if (bodies.Count == 0) return d;
            MeasureBodies mb = part.MeasureManager.NewMassProperties(MassUnits(part), 0.99, bodies.Cast<IBody>().ToArray());
            try
            {
                d["volume"] = R(mb.Volume);
                d["area"] = R(mb.Area);
                d["centroid"] = Arr(mb.Centroid);
            }
            finally
            {
                mb.Dispose();
            }
            return d;
        }

        // ------------------------------------------------------------------ summaries

        public static Dictionary<string, object> BodySummary(Part part, Body b, bool mass)
        {
            var d = D("body", BodyLabel(b), "tag", "#" + (uint)b.Tag, "solid", b.IsSolidBody);
            try
            {
                double[] box = BBox(b);
                d["bbox"] = R(box);
                d["size"] = new[] { R(box[3] - box[0]), R(box[4] - box[1]), R(box[5] - box[2]) };
            }
            catch (Exception) { }
            if (mass && b.IsSolidBody)
            {
                try
                {
                    Dictionary<string, object> m = MassProps(part, new List<Body> { b });
                    d["volume"] = m["volume"];
                }
                catch (Exception e)
                {
                    d["volume_error"] = e.Message;
                }
            }
            try
            {
                d["faces"] = b.GetFaces().Length;
                d["edges"] = b.GetEdges().Length;
            }
            catch (Exception) { }
            return d;
        }

        public static Dictionary<string, object> FeatureRef(Feature f)
        {
            var d = D("feature", SafeDisplayName(f), "id", f.JournalIdentifier, "tag", "#" + (uint)f.Tag);
            string n = SafeName(f);
            if (n != "") d["name"] = n;
            return d;
        }

        static int solidsBeforeBoolean = -1;

        /// <summary>Call before committing a feature with a boolean: Result() then warns when the
        /// tool missed the target and NX left a separate body.</summary>
        public static void ExpectBoolean(bool on)
        {
            solidsBeforeBoolean = on ? Solids(Work()).Count : -1;
        }

        /// <summary>Standard result of a modelling op: the new feature and the state of all solids.</summary>
        public static Dictionary<string, object> Result(Ctx c, Feature f, string name)
        {
            Part part = Work();
            if (solidsBeforeBoolean >= 0)
            {
                int now = Solids(part).Count;
                if (now > solidsBeforeBoolean)
                    c.Warn("The boolean did not combine: the new geometry does not touch the target, so NX kept it as a separate body (" +
                           now + " solids now). Undo and move it, or this is intended.");
                solidsBeforeBoolean = -1;
            }
            if (f != null && !string.IsNullOrEmpty(name))
            {
                try { f.SetName(name); } catch (Exception e) { c.Warn("could not name feature: " + e.Message); }
            }
            var r = new Dictionary<string, object>();
            if (f != null) r = FeatureRef(f);
            r["solids"] = Solids(part).Select(b => BodySummary(part, b, true)).ToList();
            return r;
        }

        // ------------------------------------------------------------------ expressions

        public static Expression FindExpression(Part part, string name)
        {
            foreach (Expression e in part.Expressions.ToArray())
            {
                if (e.Name == name) return e;
            }
            return null;
        }

        public static Unit UnitFor(Part part, string unit)
        {
            if (unit == null) unit = "length";
            switch (unit.Trim().ToLowerInvariant())
            {
                case "length":
                case "len": return part.UnitCollection.FindObject(part.PartUnits == BasePart.Units.Inches ? "Inch" : "MilliMeter");
                case "mm": return part.UnitCollection.FindObject("MilliMeter");
                case "in":
                case "inch": return part.UnitCollection.FindObject("Inch");
                case "deg":
                case "angle":
                case "degrees": return part.UnitCollection.FindObject("Degrees");
                case "none":
                case "number":
                case "": return null;
                default:
                    return part.UnitCollection.FindObject(unit);
            }
        }

        // ------------------------------------------------------------------ display

        public static int ColorIndex(object spec)
        {
            if (P.IsNumber(spec)) return (int)P.ToDouble(spec);
            double[] rgb = null;
            string s = spec as string;
            if (s != null)
            {
                s = s.Trim().ToLowerInvariant();
                var named = new Dictionary<string, double[]>
                {
                    { "red", new[] { 0.85, 0.1, 0.1 } }, { "green", new[] { 0.1, 0.65, 0.2 } }, { "blue", new[] { 0.15, 0.35, 0.85 } },
                    { "yellow", new[] { 0.95, 0.85, 0.1 } }, { "orange", new[] { 0.95, 0.5, 0.1 } }, { "white", new[] { 1.0, 1.0, 1.0 } },
                    { "black", new[] { 0.05, 0.05, 0.05 } }, { "gray", new[] { 0.55, 0.55, 0.55 } }, { "grey", new[] { 0.55, 0.55, 0.55 } },
                    { "silver", new[] { 0.75, 0.75, 0.78 } }, { "brown", new[] { 0.5, 0.3, 0.12 } }, { "wood", new[] { 0.8, 0.6, 0.35 } },
                    { "pink", new[] { 0.95, 0.55, 0.65 } }, { "purple", new[] { 0.5, 0.2, 0.7 } }, { "cyan", new[] { 0.1, 0.75, 0.85 } },
                    { "gold", new[] { 0.85, 0.7, 0.2 } }, { "dark_gray", new[] { 0.25, 0.25, 0.27 } },
                };
                if (named.ContainsKey(s)) rgb = named[s];
                else if (s.StartsWith("#") && s.Length == 7)
                {
                    rgb = new[]
                    {
                        int.Parse(s.Substring(1, 2), NumberStyles.HexNumber) / 255.0,
                        int.Parse(s.Substring(3, 2), NumberStyles.HexNumber) / 255.0,
                        int.Parse(s.Substring(5, 2), NumberStyles.HexNumber) / 255.0,
                    };
                }
                else throw new OpError("BAD_PARAMS", "Unknown color '" + s + "'. Use a name, \"#rrggbb\", [r,g,b] (0-1) or an NX color index.");
            }
            else
            {
                rgb = P.Vec(spec, 3, "color");
                if (rgb.Any(x => x > 1.0)) rgb = rgb.Select(x => x / 255.0).ToArray();
            }
            int index;
            UF.Disp.AskClosestColor(UFConstants.UF_DISP_rgb_model, rgb, UFConstants.UF_DISP_CCM_EUCLIDEAN_DISTANCE, out index);
            return index;
        }
    }
}
