// Modelling operations: expressions, sketches, extrude/revolve, primitives, booleans,
// blends, chamfers, shell, patterns, mirror, feature management. C# 5 syntax only.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NXOpen;
using NXOpen.Features;
using NXOpen.GeometricUtilities;
using NxMcp;

namespace NxMcpOps
{
    public static partial class Ops
    {
        const SmartObject.UpdateOption UO = SmartObject.UpdateOption.WithinModeling;

        // ================================================================== expressions

        [Op(Doc = "Create/edit/delete expressions and list them.")]
        public static object expressions(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            var changed = new List<object>();
            Dictionary<string, object> set = P.Dict(p, "set");
            if (set != null)
            {
                foreach (var kv in set)
                {
                    string name = kv.Key.Trim();
                    if (!Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]*$"))
                        throw new OpError("BAD_PARAMS", "Invalid expression name '" + name + "'.");
                    object v = kv.Value;
                    string unit = null;
                    var vd = v as Dictionary<string, object>;
                    if (vd != null)
                    {
                        unit = P.Str(vd, "unit");
                        v = P.Get(vd, "value");
                    }
                    string rhs = v is string ? ((string)v).Trim() : P.Fmt(P.ToDouble(v, name));
                    Expression e = H.FindExpression(part, name);
                    if (e != null)
                    {
                        Unit u = unit != null ? H.UnitFor(part, unit) : e.Units;
                        part.Expressions.EditWithUnits(e, u, rhs);
                        changed.Add(name + " = " + rhs);
                    }
                    else
                    {
                        if (unit == null) unit = GuessUnit(name);
                        Unit u = H.UnitFor(part, unit);
                        if (u == null) part.Expressions.CreateExpression("Number", name + "=" + rhs);
                        else part.Expressions.CreateWithUnits(name + "=" + rhs, u);
                        changed.Add(name + " = " + rhs + " [" + (u == null ? "none" : u.Name) + "] (new)");
                    }
                }
            }
            IList del = P.List(p, "delete");
            if (del != null)
            {
                foreach (object n in del)
                {
                    Expression e = H.FindExpression(part, n + "");
                    if (e == null) throw new OpError("NOT_FOUND", "No expression '" + n + "'.");
                    part.Expressions.Delete(e);
                    changed.Add("deleted " + n);
                }
            }
            if (changed.Count > 0 && c.HasMark)
            {
                int errors = c.Session.UpdateManager.DoUpdate(c.Mark);
                if (errors > 0) throw new OpError("UPDATE_FAILED", "The model did not update with the new values (" + errors + " errors).");
            }
            bool all = P.Bool(p, "all", false);
            var list = new List<object>();
            foreach (Expression e in part.Expressions.ToArray())
            {
                if (!all && Regex.IsMatch(e.Name, @"^p\d+$")) continue;
                var d = H.D("name", e.Name, "rhs", e.RightHandSide);
                try { d["value"] = H.R(e.Value); } catch (Exception) { }
                try { d["unit"] = e.Units != null ? e.Units.Name : "none"; } catch (Exception) { }
                list.Add(d);
            }
            var r = H.D("changed", changed, "expressions", list);
            if (changed.Count > 0) r["solids"] = H.Solids(part).Select(b => H.BodySummary(part, b, true)).ToList();
            return r;
        }

        /// <summary>Unit for a new expression with no explicit unit: counts are unitless, angles in degrees.</summary>
        static string GuessUnit(string name)
        {
            string n = name.ToLowerInvariant();
            if (Regex.IsMatch(n, @"^(n|num|count|qty|cnt)(_|$)|(^|_)(n|count|num|qty)$|^n[A-Z]")) return "none";
            if (Regex.IsMatch(n, @"(angle|draft|_deg$|^deg_|^a_|_ang$|^ang_|twist|taper)")) return "deg";
            return "length";
        }

        // ================================================================== sketches

        /// <summary>Creates a sketch on the frame and draws the shapes in it as 3D curves.</summary>
        public static Sketch MakeSketch(Ctx c, PlaneFrame f, IList shapes, string name, out int curveCount)
        {
            Part part = H.Work();
            if (shapes == null || shapes.Count == 0) throw new OpError("BAD_PARAMS", "shapes is required (at least one shape).");
            NXOpen.Plane plane = part.Planes.CreatePlane(f.O, f.Z, UO);
            SketchInPlaceBuilder b = part.Sketches.CreateSketchInPlaceBuilder2(null);
            NXObject committed;
            try
            {
                b.PlaneReference = plane;
                try
                {
                    b.SketchOrigin = part.Points.CreatePoint(f.O);
                    b.AxisReference = part.Directions.CreateDirection(f.O, f.X, UO);
                    b.AxisOrientation = AxisOrientation.Horizontal;
                }
                catch (Exception e)
                {
                    c.Warn("sketch axis not set: " + e.Message);
                }
                committed = b.Commit();
            }
            finally
            {
                b.Destroy();
            }
            var sketch = (Sketch)committed;
            sketch.Activate(Sketch.ViewReorient.False);
            var curves = new List<Curve>();
            try
            {
                usedExpressions = false;
                foreach (object shape in shapes) curves.AddRange(ShapeCurves(part, f, shape));
                if (usedExpressions)
                    c.Warn("Expressions in sketch coordinates were evaluated once; the sketch does not follow later changes. " +
                           "Use expressions in feature parameters (distance, size, radius, count...) for associative dimensions.");
                foreach (Curve cv in curves) sketch.AddGeometry(cv, Sketch.InferConstraintsOption.InferNoConstraints);
                sketch.Update();
            }
            finally
            {
                sketch.Deactivate(Sketch.ViewReorient.False, Sketch.UpdateLevel.Model);
            }
            if (!string.IsNullOrEmpty(name))
            {
                try { sketch.SetName(name); } catch (Exception) { }
                try { sketch.Feature.SetName(name); } catch (Exception) { }
            }
            curveCount = curves.Count;
            return sketch;
        }

        static bool usedExpressions;

        /// <summary>A shape number: a number or an expression formula evaluated now (not associative).</summary>
        static double EV(object v, string what)
        {
            if (v is string)
            {
                double d;
                string t = ((string)v).Trim();
                if (double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d)) return d;
                usedExpressions = true;
                Part part = H.Work();
                Expression e = part.Expressions.CreateSystemExpression(t);
                try { return e.Value; }
                finally { try { part.Expressions.Delete(e); } catch (Exception) { } }
            }
            return P.ToDouble(v, what);
        }

        static double[] UV(object v, string what)
        {
            IList l = v as IList;
            if (l == null || l.Count != 2) throw new OpError("BAD_PARAMS", what + " must be [u, v].");
            return new[] { EV(l[0], what), EV(l[1], what) };
        }

        static double RN(Dictionary<string, object> s, string key)
        {
            if (!P.Has(s, key)) throw new OpError("BAD_PARAMS", "Missing shape parameter '" + key + "'.");
            return EV(s[key], key);
        }

        static double ON(Dictionary<string, object> s, string key, double def)
        {
            return P.Has(s, key) ? EV(s[key], key) : def;
        }

        static List<Curve> ShapeCurves(Part part, PlaneFrame f, object shapeObj)
        {
            var s = shapeObj as Dictionary<string, object>;
            if (s == null) throw new OpError("BAD_PARAMS", "Each shape must be an object with a \"type\".");
            string type = (P.Str(s, "type") ?? "").ToLowerInvariant();
            var curves = new List<Curve>();
            Func<double, double, Point3d> at = (u, v) => f.At(u, v);
            switch (type)
            {
                case "line":
                {
                    double[] a = UV(s["start"], "line.start"), b = UV(s["end"], "line.end");
                    curves.Add(part.Curves.CreateLine(at(a[0], a[1]), at(b[0], b[1])));
                    break;
                }
                case "polyline":
                case "polygon_points":
                {
                    IList pts = P.List(s, "points");
                    if (pts == null || pts.Count < 2) throw new OpError("BAD_PARAMS", "polyline needs at least 2 points.");
                    var uv = pts.Cast<object>().Select(x => UV(x, "polyline point")).ToList();
                    bool closed = P.Bool(s, "closed", true);
                    if (closed && Math.Abs(uv[0][0] - uv[uv.Count - 1][0]) < 1e-9 && Math.Abs(uv[0][1] - uv[uv.Count - 1][1]) < 1e-9)
                        uv.RemoveAt(uv.Count - 1);
                    int n = closed ? uv.Count : uv.Count - 1;
                    for (int i = 0; i < n; i++)
                    {
                        double[] a = uv[i], b = uv[(i + 1) % uv.Count];
                        if (Math.Abs(a[0] - b[0]) < 1e-12 && Math.Abs(a[1] - b[1]) < 1e-12) continue;
                        curves.Add(part.Curves.CreateLine(at(a[0], a[1]), at(b[0], b[1])));
                    }
                    break;
                }
                case "rect":
                case "rectangle":
                {
                    double x0, y0, x1, y1;
                    if (P.Has(s, "corner1"))
                    {
                        double[] a = UV(s["corner1"], "corner1"), b = UV(s["corner2"], "corner2");
                        x0 = Math.Min(a[0], b[0]); x1 = Math.Max(a[0], b[0]); y0 = Math.Min(a[1], b[1]); y1 = Math.Max(a[1], b[1]);
                    }
                    else
                    {
                        double[] cc = P.Has(s, "center") ? UV(s["center"], "center") : new double[] { 0, 0 };
                        double w = RN(s, "width"), h = RN(s, "height");
                        x0 = cc[0] - w / 2; x1 = cc[0] + w / 2; y0 = cc[1] - h / 2; y1 = cc[1] + h / 2;
                    }
                    double ang = ON(s, "angle", 0) * Math.PI / 180;
                    double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
                    var corners = new[] { new[] { x0, y0 }, new[] { x1, y0 }, new[] { x1, y1 }, new[] { x0, y1 } }
                        .Select(q => new[]
                        {
                            cx + (q[0] - cx) * Math.Cos(ang) - (q[1] - cy) * Math.Sin(ang),
                            cy + (q[0] - cx) * Math.Sin(ang) + (q[1] - cy) * Math.Cos(ang),
                        }).ToArray();
                    for (int i = 0; i < 4; i++)
                        curves.Add(part.Curves.CreateLine(at(corners[i][0], corners[i][1]), at(corners[(i + 1) % 4][0], corners[(i + 1) % 4][1])));
                    break;
                }
                case "circle":
                {
                    double[] cc = P.Has(s, "center") ? UV(s["center"], "center") : new double[] { 0, 0 };
                    double r = P.Has(s, "radius") ? RN(s, "radius") : RN(s, "diameter") / 2;
                    curves.Add(part.Curves.CreateArc(at(cc[0], cc[1]), f.X, f.Y, r, 0, 2 * Math.PI));
                    break;
                }
                case "arc":
                {
                    if (P.Has(s, "mid") || P.Has(s, "through"))
                    {
                        double[] a = UV(s["start"], "arc.start"), m = UV(P.Get(s, "mid") ?? s["through"], "arc.mid"), b = UV(s["end"], "arc.end");
                        bool flipped;
                        curves.Add(part.Curves.CreateArc(at(a[0], a[1]), at(m[0], m[1]), at(b[0], b[1]), false, out flipped));
                    }
                    else
                    {
                        double[] cc = UV(s["center"], "arc.center");
                        double r = RN(s, "radius");
                        double a0 = ON(s, "start_angle", 0) * Math.PI / 180, a1 = RN(s, "end_angle") * Math.PI / 180;
                        if (a1 < a0) a1 += 2 * Math.PI;
                        curves.Add(part.Curves.CreateArc(at(cc[0], cc[1]), f.X, f.Y, r, a0, a1));
                    }
                    break;
                }
                case "polygon":
                {
                    double[] cc = P.Has(s, "center") ? UV(s["center"], "center") : new double[] { 0, 0 };
                    int n = P.Int(s, "sides", 6);
                    if (n < 3) throw new OpError("BAD_PARAMS", "polygon needs sides >= 3.");
                    double r = P.Has(s, "across_flats") ? RN(s, "across_flats") / 2 / Math.Cos(Math.PI / n)
                             : P.Has(s, "radius") ? RN(s, "radius") : RN(s, "diameter") / 2;
                    double a0 = ON(s, "angle", 0) * Math.PI / 180;
                    for (int i = 0; i < n; i++)
                    {
                        double t0 = a0 + 2 * Math.PI * i / n, t1 = a0 + 2 * Math.PI * (i + 1) / n;
                        curves.Add(part.Curves.CreateLine(at(cc[0] + r * Math.Cos(t0), cc[1] + r * Math.Sin(t0)),
                                                          at(cc[0] + r * Math.Cos(t1), cc[1] + r * Math.Sin(t1))));
                    }
                    break;
                }
                case "slot":
                {
                    double[] a = UV(s["start"], "slot.start"), b = UV(s["end"], "slot.end");
                    double r = RN(s, "width") / 2;
                    double dx = b[0] - a[0], dy = b[1] - a[1], len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 1e-9) throw new OpError("BAD_PARAMS", "slot start and end coincide; use a circle.");
                    double nx = -dy / len * r, ny = dx / len * r;
                    double th = Math.Atan2(dy, dx);
                    curves.Add(part.Curves.CreateLine(at(a[0] + nx, a[1] + ny), at(b[0] + nx, b[1] + ny)));
                    curves.Add(part.Curves.CreateLine(at(b[0] - nx, b[1] - ny), at(a[0] - nx, a[1] - ny)));
                    curves.Add(part.Curves.CreateArc(at(b[0], b[1]), f.X, f.Y, r, th - Math.PI / 2, th + Math.PI / 2));
                    curves.Add(part.Curves.CreateArc(at(a[0], a[1]), f.X, f.Y, r, th + Math.PI / 2, th + 3 * Math.PI / 2));
                    break;
                }
                default:
                    throw new OpError("BAD_PARAMS", "Unknown shape type '" + type + "'. Use line, polyline, rect, circle, arc, polygon, slot.");
            }
            return curves;
        }

        static PlaneFrame FrameOfSketch(Sketch k)
        {
            Matrix3x3 m = k.Orientation.Element;
            return new PlaneFrame
            {
                O = k.Origin,
                X = new Vector3d(m.Xx, m.Xy, m.Xz),
                Y = new Vector3d(m.Yx, m.Yy, m.Yz),
                Z = new Vector3d(m.Zx, m.Zy, m.Zz),
                Name = "sketch",
            };
        }

        [Op(Doc = "Create a sketch on a plane with lines, polylines, rectangles, circles, arcs, polygons and slots.")]
        public static object sketch(Ctx c, Dictionary<string, object> p)
        {
            PlaneFrame f = H.Plane(c, P.Get(p, "plane"));
            int n;
            Sketch k = MakeSketch(c, f, P.List(p, "shapes"), P.Str(p, "name"), out n);
            var r = SketchRef(k);
            r["curves"] = n;
            r["frame"] = f.ToDict();
            return r;
        }

        static Dictionary<string, object> SketchRef(Sketch k)
        {
            var r = H.D("sketch", H.SafeName(k) != "" ? H.SafeName(k) : k.JournalIdentifier, "tag", "#" + (uint)k.Tag);
            try { r["feature"] = k.Feature.GetFeatureName(); } catch (Exception) { }
            return r;
        }

        /// <summary>Profile = an existing sketch ("sketch") or new shapes on a plane ("plane" + "shapes").</summary>
        static Sketch Profile(Ctx c, Dictionary<string, object> p, string featureName, out PlaneFrame frame, out bool created)
        {
            if (P.Has(p, "sketch"))
            {
                Sketch k = H.Sketch(c, p["sketch"]);
                frame = FrameOfSketch(k);
                created = false;
                return k;
            }
            frame = H.Plane(c, P.Get(p, "plane"));
            int n;
            created = true;
            return MakeSketch(c, frame, P.List(p, "shapes"), string.IsNullOrEmpty(featureName) ? null : featureName + "_sketch", out n);
        }

        static Section SectionOf(Part part, Sketch k)
        {
            Section sec = part.Sections.CreateSection(0.0095, 0.01, 0.5);
            sec.AllowSelfIntersection(true);
            SelectionIntentRuleOptions opts = part.ScRuleFactory.CreateRuleOptions();
            SelectionIntentRule rule = part.ScRuleFactory.CreateRuleCurveFeature(new Feature[] { k.Feature }, null, opts);
            opts.Dispose();
            sec.AddToSection(new SelectionIntentRule[] { rule }, null, null, null, new Point3d(0, 0, 0), Section.Mode.Create, false);
            return sec;
        }

        // ================================================================== booleans inside features

        static BooleanOperation.BooleanType BoolType(string s)
        {
            switch ((s ?? "none").Trim().ToLowerInvariant())
            {
                case "none":
                case "create":
                case "new": return BooleanOperation.BooleanType.Create;
                case "unite":
                case "union":
                case "add": return BooleanOperation.BooleanType.Unite;
                case "subtract":
                case "cut":
                case "remove": return BooleanOperation.BooleanType.Subtract;
                case "intersect": return BooleanOperation.BooleanType.Intersect;
            }
            throw new OpError("BAD_PARAMS", "boolean must be none, unite, subtract or intersect.");
        }

        static Body[] Targets(Ctx c, Dictionary<string, object> p)
        {
            object t = P.Get(p, "target");
            if (t == null) return new[] { H.Body(c, null) };
            IList l = P.AsList(t);
            return l.Cast<object>().Select(x => H.Body(c, x)).ToArray();
        }

        static void ApplyBoolean(Ctx c, BooleanOperation bo, Dictionary<string, object> p)
        {
            BooleanOperation.BooleanType t = BoolType(P.Str(p, "boolean"));
            bo.Type = t;
            H.ExpectBoolean(t != BooleanOperation.BooleanType.Create);
            if (t != BooleanOperation.BooleanType.Create) bo.SetTargetBodies(Targets(c, p));
        }

        // ================================================================== extrude / revolve

        [Op(Doc = "Extrude a sketch or inline shapes, with optional boolean, draft, symmetric or through-all limits.")]
        public static object extrude(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            string name = P.Str(p, "name");
            PlaneFrame fr;
            bool created;
            Sketch k = Profile(c, p, name, out fr, out created);
            Section sec = SectionOf(part, k);
            Vector3d dir = P.Has(p, "direction") ? H.Dir(p["direction"], "direction") : fr.Z;
            if (P.Bool(p, "reverse", false)) dir = H.Neg(dir);
            ExtrudeBuilder b = part.Features.CreateExtrudeBuilder(null);
            Feature f;
            try
            {
                b.Section = sec;
                b.AllowSelfIntersectingSection(true);
                b.DistanceTolerance = 0.01;
                b.Direction = part.Directions.CreateDirection(fr.O, dir, UO);
                if (P.Bool(p, "through_all", false))
                {
                    b.Limits.StartExtend.Value.RightHandSide = P.Expr(p, "start", "0");
                    b.Limits.EndExtend.TrimType = Extend.ExtendType.ThroughAll;
                }
                else if (P.Bool(p, "symmetric", false))
                {
                    string d = P.Expr(p, "distance", P.Expr(p, "end", null));
                    if (d == null) throw new OpError("BAD_PARAMS", "symmetric needs distance (total length).");
                    b.Limits.StartExtend.Value.RightHandSide = "-(" + d + ")/2";
                    b.Limits.EndExtend.Value.RightHandSide = "(" + d + ")/2";
                }
                else
                {
                    string end = P.Expr(p, "end", P.Expr(p, "distance", null));
                    if (end == null) throw new OpError("BAD_PARAMS", "Give distance (or start/end, symmetric, through_all).");
                    b.Limits.StartExtend.Value.RightHandSide = P.Expr(p, "start", "0");
                    b.Limits.EndExtend.Value.RightHandSide = end;
                }
                if (P.Has(p, "draft"))
                {
                    b.Draft.DraftOption = SimpleDraft.SimpleDraftType.SimpleFromProfile;
                    b.Draft.FrontDraftAngle.RightHandSide = P.Expr(p, "draft", "0");
                }
                ApplyBoolean(c, b.BooleanOperation, p);
                f = b.CommitFeature();
            }
            finally
            {
                b.Destroy();
            }
            var r = H.Result(c, f, name);
            r["profile"] = SketchRef(k);
            r["direction"] = H.Arr(dir);
            return r;
        }

        static void AxisSpec(Dictionary<string, object> p, out Point3d o, out Vector3d v)
        {
            object a = P.Get(p, "axis") ?? "Z";
            var d = a as Dictionary<string, object>;
            if (d != null)
            {
                o = P.Has(d, "origin") ? H.Point(d["origin"], "axis.origin") : new Point3d(0, 0, 0);
                v = H.Dir(P.Get(d, "direction"), "axis.direction");
            }
            else
            {
                o = new Point3d(0, 0, 0);
                v = H.Dir(a, "axis");
            }
        }

        [Op(Doc = "Revolve a sketch or inline shapes about an axis.")]
        public static object revolve(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            string name = P.Str(p, "name");
            PlaneFrame fr;
            bool created;
            Sketch k = Profile(c, p, name, out fr, out created);
            Section sec = SectionOf(part, k);
            Point3d ao;
            Vector3d av;
            AxisSpec(p, out ao, out av);
            RevolveBuilder b = part.Features.CreateRevolveBuilder(null);
            Feature f;
            try
            {
                b.Section = sec;
                b.Tolerance = 0.01;
                b.Axis = H.Axis(part, ao, av);
                b.Limits.StartExtend.Value.RightHandSide = P.Expr(p, "start_angle", "0");
                b.Limits.EndExtend.Value.RightHandSide = P.Expr(p, "end_angle", P.Expr(p, "angle", "360"));
                ApplyBoolean(c, b.BooleanOperation, p);
                f = b.CommitFeature();
            }
            finally
            {
                b.Destroy();
            }
            var r = H.Result(c, f, name);
            r["profile"] = SketchRef(k);
            return r;
        }

        // ================================================================== primitives

        [Op(Doc = "Block, cylinder or sphere with optional boolean.")]
        public static object primitive(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            string type = (P.ReqStr(p, "type")).ToLowerInvariant();
            BooleanOperation.BooleanType bt = BoolType(P.Str(p, "boolean"));
            Body[] targets = bt == BooleanOperation.BooleanType.Create ? null : Targets(c, p);
            Feature f;
            if (type == "block" || type == "box")
            {
                IList size = P.List(p, "size");
                if (size == null || size.Count != 3) throw new OpError("BAD_PARAMS", "block needs size [x, y, z].");
                string[] sz = size.Cast<object>().Select(x => x is string ? (string)x : P.Fmt(P.ToDouble(x))).ToArray();
                Point3d origin;
                if (P.Has(p, "center"))
                {
                    double[] cc = P.Vec(p["center"], 3, "center");
                    double[] sn = size.Cast<object>().Select(x => P.ToDouble(x, "size (numbers when using center)")).ToArray();
                    origin = new Point3d(cc[0] - sn[0] / 2, cc[1] - sn[1] / 2, cc[2] - sn[2] / 2);
                }
                else origin = P.Has(p, "origin") ? H.Point(p["origin"], "origin") : new Point3d(0, 0, 0);
                BlockFeatureBuilder b = part.Features.CreateBlockFeatureBuilder(null);
                try
                {
                    b.Type = BlockFeatureBuilder.Types.OriginAndEdgeLengths;
                    b.SetOriginAndLengths(origin, sz[0], sz[1], sz[2]);
                    b.BooleanOption.Type = bt;
                    H.ExpectBoolean(bt != BooleanOperation.BooleanType.Create);
                    if (targets != null) b.BooleanOption.SetTargetBodies(targets);
                    f = b.CommitFeature();
                }
                finally
                {
                    b.Destroy();
                }
            }
            else if (type == "cylinder")
            {
                Point3d o = P.Has(p, "origin") ? H.Point(p["origin"], "origin") : new Point3d(0, 0, 0);
                Vector3d d = P.Has(p, "direction") ? H.Dir(p["direction"], "direction") : new Vector3d(0, 0, 1);
                string dia = P.Has(p, "diameter") ? P.ReqExpr(p, "diameter") : "2*(" + P.ReqExpr(p, "radius") + ")";
                CylinderBuilder b = part.Features.CreateCylinderBuilder(null);
                try
                {
                    b.Type = CylinderBuilder.Types.AxisDiameterAndHeight;
                    b.Diameter.RightHandSide = dia;
                    b.Height.RightHandSide = P.ReqExpr(p, "height");
                    b.Axis = H.Axis(part, o, d);
                    b.BooleanOption.Type = bt;
                    H.ExpectBoolean(bt != BooleanOperation.BooleanType.Create);
                    if (targets != null) b.BooleanOption.SetTargetBodies(targets);
                    f = b.CommitFeature();
                }
                finally
                {
                    b.Destroy();
                }
            }
            else if (type == "sphere")
            {
                Point3d o = P.Has(p, "center") ? H.Point(p["center"], "center") : new Point3d(0, 0, 0);
                string dia = P.Has(p, "diameter") ? P.ReqExpr(p, "diameter") : "2*(" + P.ReqExpr(p, "radius") + ")";
                SphereBuilder b = part.Features.CreateSphereBuilder(null);
                try
                {
                    b.Type = SphereBuilder.Types.CenterPointAndDiameter;
                    b.CenterPoint = part.Points.CreatePoint(o);
                    b.Diameter.RightHandSide = dia;
                    b.BooleanOption.Type = bt;
                    H.ExpectBoolean(bt != BooleanOperation.BooleanType.Create);
                    if (targets != null) b.BooleanOption.SetTargetBodies(targets);
                    f = b.CommitFeature();
                }
                finally
                {
                    b.Destroy();
                }
            }
            else throw new OpError("BAD_PARAMS", "type must be block, cylinder or sphere (use revolve for cones).");
            return H.Result(c, f, P.Str(p, "name"));
        }

        // ================================================================== boolean

        [Op(Doc = "Unite, subtract or intersect bodies.")]
        public static object boolean(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            string op = P.ReqStr(p, "operation").ToLowerInvariant();
            Feature.BooleanType t;
            if (op == "unite" || op == "union" || op == "add") t = Feature.BooleanType.Unite;
            else if (op == "subtract" || op == "cut") t = Feature.BooleanType.Subtract;
            else if (op == "intersect") t = Feature.BooleanType.Intersect;
            else throw new OpError("BAD_PARAMS", "operation must be unite, subtract or intersect.");
            Body target = H.Body(c, P.Get(p, "target") ?? (object)"");
            List<Body> tools = H.Bodies(c, P.Get(p, "tools") ?? P.Get(p, "tool"));
            tools = tools.Where(x => x.Tag != target.Tag).ToList();
            if (tools.Count == 0) throw new OpError("BAD_PARAMS", "tools is required (bodies other than the target).");
            BooleanBuilder b = part.Features.CreateBooleanBuilderUsingCollector(null);
            Feature f;
            try
            {
                b.Operation = t;
                b.Tolerance = 0.01;
                b.Targets.Add(target);
                try { b.BooleanRegionSelect.AssignTargets(new TaggedObject[] { target }); } catch (Exception) { }
                b.ToolBodyCollector = H.BodyCollector(part, tools);
                b.RetainTool = P.Bool(p, "keep_tools", false);
                b.RetainTarget = P.Bool(p, "keep_target", false);
                f = b.Commit() as Feature;
            }
            finally
            {
                b.Destroy();
            }
            return H.Result(c, f, P.Str(p, "name"));
        }

        // ================================================================== blend / chamfer / shell

        [Op(Doc = "Edge blend (fillet). edges: edge spec(s); radius: number/expression. Or sets: [{edges, radius}].")]
        public static object blend(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            var sets = new List<KeyValuePair<List<Edge>, string>>();
            IList setList = P.List(p, "sets");
            if (setList != null)
            {
                foreach (object o in setList)
                {
                    var d = o as Dictionary<string, object>;
                    if (d == null) throw new OpError("BAD_PARAMS", "sets entries must be {edges, radius}.");
                    sets.Add(new KeyValuePair<List<Edge>, string>(H.Edges(c, d["edges"], P.Get(p, "body")), P.ReqExpr(d, "radius")));
                }
            }
            else
            {
                sets.Add(new KeyValuePair<List<Edge>, string>(H.Edges(c, P.Get(p, "edges"), P.Get(p, "body")), P.ReqExpr(p, "radius")));
            }
            EdgeBlendBuilder b = part.Features.CreateEdgeBlendBuilder(null);
            Feature f;
            try
            {
                b.Tolerance = 0.01;
                try
                {
                    b.RemoveSelfIntersection = true;
                    b.PatchComplexGeometryAreas = true;
                    b.LimitFailingAreas = true;
                    b.RollOverSmoothEdge = true;
                    b.RollOntoEdge = true;
                    b.MoveSharpEdge = true;
                }
                catch (Exception) { }
                foreach (var s in sets) b.AddChainset(H.EdgeCollector(part, s.Key), s.Value);
                f = b.CommitFeature();
            }
            finally
            {
                b.Destroy();
            }
            var r = H.Result(c, f, P.Str(p, "name"));
            r["edges"] = sets.Sum(s => s.Key.Count);
            return r;
        }

        [Op(Doc = "Chamfer edges: distance (symmetric), distance+distance2, or distance+angle.")]
        public static object chamfer(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            List<Edge> edges = H.Edges(c, P.Get(p, "edges"), P.Get(p, "body"));
            ChamferBuilder b = part.Features.CreateChamferBuilder(null);
            Feature f;
            try
            {
                string d1 = P.ReqExpr(p, "distance");
                if (P.Has(p, "angle"))
                {
                    b.Option = ChamferBuilder.ChamferOption.OffsetAndAngle;
                    b.FirstOffset = d1;
                    b.Angle = P.ReqExpr(p, "angle");
                }
                else if (P.Has(p, "distance2"))
                {
                    b.Option = ChamferBuilder.ChamferOption.TwoOffsets;
                    b.FirstOffset = d1;
                    b.SecondOffset = P.ReqExpr(p, "distance2");
                }
                else
                {
                    b.Option = ChamferBuilder.ChamferOption.SymmetricOffsets;
                    b.FirstOffset = d1;
                    b.SecondOffset = d1;
                }
                b.Method = ChamferBuilder.OffsetMethod.EdgesAlongFaces;
                b.ReverseOffsets = P.Bool(p, "reverse", false);
                b.Tolerance = 0.01;
                b.SmartCollector = H.EdgeCollector(part, edges);
                f = b.CommitFeature();
            }
            finally
            {
                b.Destroy();
            }
            var r = H.Result(c, f, P.Str(p, "name"));
            r["edges"] = edges.Count;
            return r;
        }

        [Op(Doc = "Shell a solid: remove faces (open) and keep a wall thickness; no faces = closed hollow.")]
        public static object shell(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            Body body = H.Body(c, P.Get(p, "body"));
            ShellBuilder b = part.Features.CreateShellBuilder(null);
            Feature f;
            try
            {
                b.Tolerance = 0.01;
                b.Body = body;  // required even when faces are removed ("Invalid shell data" otherwise)
                b.SetDefaultThickness(P.ReqExpr(p, "thickness"));
                if (P.Bool(p, "outward", false)) b.DefaultThicknessFlip = true;
                if (P.Has(p, "remove_faces"))
                {
                    List<Face> faces = H.Faces(c, p["remove_faces"], P.Get(p, "body"));
                    b.RemovedFacesCollector = H.FaceCollector(part, faces);
                }
                f = b.CommitFeature();
            }
            finally
            {
                b.Destroy();
            }
            return H.Result(c, f, P.Str(p, "name"));
        }

        // ================================================================== pattern / mirror

        [Op(Doc = "Pattern features: circular (axis, count, angle) or linear (direction, count, spacing [, direction2, count2, spacing2]).")]
        public static object pattern(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            List<Feature> feats = H.Features(c, P.Get(p, "features"));
            string kind = (P.Str(p, "kind") ?? P.Str(p, "type") ?? "circular").ToLowerInvariant();
            PatternFeatureBuilder b = part.Features.CreatePatternFeatureBuilder(null);
            Feature f;
            try
            {
                b.FeatureList.Add(feats.ToArray());
                if (kind == "circular")
                {
                    Point3d ao;
                    Vector3d av;
                    AxisSpec(p, out ao, out av);
                    string count = P.ReqExpr(p, "count");
                    b.PatternService.PatternType = PatternDefinition.PatternEnum.Circular;
                    CircularPattern cp = b.PatternService.CircularDefinition;
                    cp.RotationAxis = H.Axis(part, ao, av);
                    if (P.Has(p, "span"))
                    {
                        cp.AngularSpacing.SpaceType = PatternSpacing.SpacingType.Span;
                        cp.AngularSpacing.NCopies.RightHandSide = count;
                        cp.AngularSpacing.SpanAngle.RightHandSide = P.ReqExpr(p, "span");
                    }
                    else
                    {
                        cp.AngularSpacing.SpaceType = PatternSpacing.SpacingType.Offset;
                        cp.AngularSpacing.NCopies.RightHandSide = count;
                        cp.AngularSpacing.PitchAngle.RightHandSide = P.Expr(p, "angle", "360/(" + count + ")");
                    }
                }
                else if (kind == "linear")
                {
                    b.PatternService.PatternType = PatternDefinition.PatternEnum.Linear;
                    RectangularPattern rp = b.PatternService.RectangularDefinition;
                    Vector3d d1 = H.Dir(P.Get(p, "direction"), "direction");
                    rp.XDirection = part.Directions.CreateDirection(new Point3d(0, 0, 0), d1, UO);
                    rp.XSpacing.SpaceType = PatternSpacing.SpacingType.Offset;
                    rp.XSpacing.NCopies.RightHandSide = P.ReqExpr(p, "count");
                    rp.XSpacing.PitchDistance.RightHandSide = P.ReqExpr(p, "spacing");
                    if (P.Has(p, "direction2"))
                    {
                        rp.UseYDirectionToggle = true;
                        rp.YDirection = part.Directions.CreateDirection(new Point3d(0, 0, 0), H.Dir(p["direction2"], "direction2"), UO);
                        rp.YSpacing.SpaceType = PatternSpacing.SpacingType.Offset;
                        rp.YSpacing.NCopies.RightHandSide = P.ReqExpr(p, "count2");
                        rp.YSpacing.PitchDistance.RightHandSide = P.ReqExpr(p, "spacing2");
                    }
                }
                else throw new OpError("BAD_PARAMS", "kind must be circular or linear (use mirror for mirroring).");
                f = b.CommitFeature();
            }
            finally
            {
                b.Destroy();
            }
            return H.Result(c, f, P.Str(p, "name"));
        }

        [Op(Doc = "Mirror features (pattern-mirror) or bodies across a plane.")]
        public static object mirror(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            PlaneFrame pl = H.Plane(c, P.Get(p, "plane") ?? "YZ");
            NXOpen.Plane plane = part.Planes.CreatePlane(pl.O, pl.Z, UO);
            Feature f;
            if (P.Has(p, "features"))
            {
                List<Feature> feats = H.Features(c, p["features"]);
                // Pattern-Feature "mirror" refuses ordinary extrudes ("Feature cannot be mirrored");
                // the Mirror Feature command handles them.
                MirrorFeatureBuilder b = part.Features.CreateMirrorFeatureBuilder(null);
                try
                {
                    b.FeatureSet.Add(feats.ToArray());
                    b.PlaneOption = MirrorFeatureBuilder.PlaneOptions.New;
                    b.PlaneConstructor = plane;
                    f = b.CommitFeature();
                }
                finally
                {
                    b.Destroy();
                }
            }
            else
            {
                List<Body> bodies = H.Bodies(c, P.Get(p, "bodies") ?? P.Get(p, "body") ?? (object)"");
                MirrorBodyBuilder b = part.Features.CreateMirrorBodyBuilder(null);
                try
                {
                    b.MirrorBodyCollector.ReplaceRules(new SelectionIntentRule[] { part.ScRuleFactory.CreateRuleBodyDumb(bodies.ToArray(), true) }, false);
                    var m = new Matrix3x3
                    {
                        Xx = pl.X.X, Xy = pl.X.Y, Xz = pl.X.Z,
                        Yx = pl.Y.X, Yy = pl.Y.Y, Yz = pl.Y.Z,
                        Zx = pl.Z.X, Zy = pl.Z.Y, Zz = pl.Z.Z,
                    };
                    DatumPlane dp = part.Datums.CreateFixedDatumPlane(pl.O, m);
                    b.Plane.Value = dp;
                    f = b.CommitFeature();
                }
                finally
                {
                    b.Destroy();
                }
                if (P.Bool(p, "unite", false))
                {
                    c.Warn("unite after mirror: call nx_boolean to unite the mirrored body.");
                }
            }
            return H.Result(c, f, P.Str(p, "name"));
        }

        // ================================================================== feature management

        [Op(Doc = "delete | suppress | unsuppress | rename features.")]
        public static object features(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            string action = P.ReqStr(p, "action").ToLowerInvariant();
            List<Feature> feats = H.Features(c, P.Get(p, "features"));
            var names = feats.Select(H.FeatureLabel).ToList();
            switch (action)
            {
                case "delete":
                    c.Session.UpdateManager.ClearDeleteList();
                    c.Session.UpdateManager.AddToDeleteList(feats.Cast<NXObject>().ToArray());
                    break;
                case "suppress":
                    part.Features.SuppressFeatures(feats.ToArray());
                    break;
                case "unsuppress":
                    part.Features.UnsuppressFeatures(feats.ToArray());
                    break;
                case "rename":
                    if (feats.Count != 1) throw new OpError("BAD_PARAMS", "rename takes one feature.");
                    feats[0].SetName(P.ReqStr(p, "name"));
                    break;
                default:
                    throw new OpError("BAD_PARAMS", "action must be delete, suppress, unsuppress or rename.");
            }
            if (c.HasMark)
            {
                int errors = c.Session.UpdateManager.DoUpdate(c.Mark);
                if (errors > 0) throw new OpError("UPDATE_FAILED", "Model update failed (" + errors + " errors).");
            }
            var r = H.D("action", action, "features", names);
            r["solids"] = H.Solids(part).Select(b => H.BodySummary(part, b, true)).ToList();
            return r;
        }
    }
}
