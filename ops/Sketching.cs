// Sketches the way an engineer draws them: curves, then geometric constraints (coincident, horizontal,
// vertical, tangent, equal, on-axis, on-edge), then driving dimensions placed logically:
//   * size dimensions belong to each shape (width/height, diameter, segment lengths: overall first);
//   * position dimensions go from the NEAREST reference: the sketch origin, a projected model edge,
//     or an earlier shape (not everything from one point);
//   * a point that lies on an axis or an edge gets a point-on-curve constraint instead of a dimension.
// A candidate that would over-constrain the sketch is deleted again, so the result is never
// over-constrained; the remaining degrees of freedom are counted and reported.
// Shape values given as expression formulas ("L/2") are bound to the matching dimensions.
// C# 5 syntax only.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NXOpen;
using NXOpen.Features;
using NxMcp;

namespace NxMcpOps
{
    /// <summary>One shape of a sketch: its curves plus what it was made from.</summary>
    public sealed class ShapeRec
    {
        public int Index;
        public string Type;
        public string Label;
        public Dictionary<string, object> Spec;
        public List<Curve> Curves = new List<Curve>();
        public Curve RefCircle;                 // polygon construction circle
        public double[] Center;
        public bool FromCenter;
        public double Width, Height, Radius;
        public bool Rotated;
        /// <summary>Formulas given for shape values (width, height, diameter, radius, cx, cy, across_flats).</summary>
        public Dictionary<string, string> F = new Dictionary<string, string>();
    }

    /// <summary>A point of sketch geometry, usable in constraints and dimensions.</summary>
    sealed class GPt
    {
        public NXObject Obj;
        public Sketch.ConstraintPointType CP;
        public Sketch.AssocType AT;
        public double U, V;

        public GPt(NXObject o, Sketch.ConstraintPointType cp, Sketch.AssocType at, double u, double v)
        {
            Obj = o; CP = cp; AT = at; U = u; V = v;
        }
    }

    /// <summary>Something positions can be measured from.</summary>
    sealed class SRef
    {
        public string Name;
        public int Rank;              // 0 origin, 1 projected model geometry, 2 earlier shapes
        public NXObject Obj;          // geometry for dimensions
        public Sketch.AssocType AT;   // how to use Obj in a dimension
        public Sketch.ConstraintPointType CP;
        public bool IsPoint;          // a point: fixes both coordinates
        public bool LineU;            // a vertical line: fixes u along its whole length
        public bool LineV;            // a horizontal line: fixes v
        public double U, V;
        public bool Origin;
    }

    sealed class DimRec
    {
        public SketchDimensionalConstraint Con;
        public string What;
        public string Formula;
    }

    /// <summary>Adds constraints and dimensions to an active sketch.</summary>
    sealed class SketchSolver
    {
        const double Eps = 1e-6;
        public Ctx C;
        public Part Part;
        public Sketch K;
        public PlaneFrame F;
        public DatumAxis AxU, AxV;
        public NXObject Org;
        public string Mode = "auto";           // auto | radial (revolve about the sketch v axis at u = 0)
        public List<SRef> Refs = new List<SRef>();
        public List<DimRec> Dims = new List<DimRec>();
        public List<string> Notes = new List<string>();
        public int Dof, Constraints, Redundant;
        double gap = 5;
        int dimCount;
        int shapeDof;
        List<Arc> circlesSoFar = new List<Arc>();

        // ------------------------------------------------------------------ coordinates

        public double U(Point3d p) { return (p.X - F.O.X) * F.X.X + (p.Y - F.O.Y) * F.X.Y + (p.Z - F.O.Z) * F.X.Z; }
        public double V(Point3d p) { return (p.X - F.O.X) * F.Y.X + (p.Y - F.O.Y) * F.Y.Y + (p.Z - F.O.Z) * F.Y.Z; }

        double[] CurveUV(Curve cv, double t)
        {
            double[] pt = new double[3], tan = new double[3], pn = new double[3], bn = new double[3];
            double tor, rad;
            H.UF.Modl.AskCurveProps(cv.Tag, t, pt, tan, pn, bn, out tor, out rad);
            Point3d p = new Point3d(pt[0], pt[1], pt[2]);
            double tu = tan[0] * F.X.X + tan[1] * F.X.Y + tan[2] * F.X.Z, tv = tan[0] * F.Y.X + tan[1] * F.Y.Y + tan[2] * F.Y.Z;
            double tl = Math.Sqrt(tu * tu + tv * tv);
            if (tl > 1e-12) { tu /= tl; tv /= tl; }
            return new[] { U(p), V(p), tu, tv };
        }

        // ------------------------------------------------------------------ setup

        public void FindDatums()
        {
            DatumCsys d = null;
            try
            {
                string ji = K.Feature.JournalIdentifier;      // SKETCH(n) -> its CSYS is SKETCH(n:1B)
                d = part().Features.FindObject(ji.Substring(0, ji.Length - 1) + ":1B)") as DatumCsys;
            }
            catch (Exception) { }
            if (d == null)
            {
                foreach (Feature fe in part().Features)
                {
                    var dc = fe as DatumCsys;
                    if (dc == null) continue;
                    DatumAxis u, v; NXObject o;
                    if (AxesOf(dc, out u, out v, out o) && H.Dist(((NXOpen.Point)o).Coordinates, F.O) < 1e-6) d = dc;
                }
            }
            if (d == null || !AxesOf(d, out AxU, out AxV, out Org))
            {
                Notes.Add("sketch datum CSYS not found: positions are not tied to the origin");
                return;
            }
            Refs.Add(new SRef { Name = "origin", Rank = 0, Obj = Org, AT = Sketch.AssocType.None, IsPoint = true, U = 0, V = 0, Origin = true });
        }

        Part part() { return Part; }

        bool AxesOf(DatumCsys dc, out DatumAxis u, out DatumAxis v, out NXObject org)
        {
            u = null; v = null; org = null;
            Tag csysT, orgT;
            Tag[] dax, dpl;
            try { H.UF.Modl.AskDatumCsysComponents(dc.Tag, out csysT, out orgT, out dax, out dpl); }
            catch (Exception) { return false; }
            org = (NXObject)NXOpen.Utilities.NXObjectManager.Get(orgT);
            foreach (Tag t in dax)
            {
                var a = NXOpen.Utilities.NXObjectManager.Get(t) as DatumAxis;
                if (a == null) continue;
                Vector3d dv = a.Direction;
                if (Math.Abs(Math.Abs(H.Dot(dv, F.X)) - 1) < 1e-6) u = a;
                else if (Math.Abs(Math.Abs(H.Dot(dv, F.Y)) - 1) < 1e-6) v = a;
            }
            return u != null && v != null && org != null;
        }

        public void SetSize(IEnumerable<ShapeRec> shapes)
        {
            double u0 = 0, u1 = 0, v0 = 0, v1 = 0;
            foreach (ShapeRec s in shapes)
                foreach (Curve cv in s.Curves)
                    for (int i = 0; i <= 4; i++)
                    {
                        double[] q = CurveUV(cv, i / 4.0);
                        u0 = Math.Min(u0, q[0]); u1 = Math.Max(u1, q[0]); v0 = Math.Min(v0, q[1]); v1 = Math.Max(v1, q[1]);
                    }
            gap = Math.Max(Math.Max(u1 - u0, v1 - v0) * 0.08, 1.0);
        }

        // ------------------------------------------------------------------ projected references

        public List<Curve> Project(List<Edge> edges)
        {
            var result = new List<Curve>();
            if (edges == null || edges.Count == 0) return result;
            var before = new HashSet<Tag>(K.GetAllGeometry().Select(g => g.Tag));
            SketchProjectBuilder pb = Part.Sketches.CreateProjectBuilder(null);
            try
            {
                pb.Tolerance = 0.01;
                SelectionIntentRule rule = Part.ScRuleFactory.CreateRuleEdgeDumb(edges.ToArray());
                pb.Section.AddToSection(new SelectionIntentRule[] { rule }, null, null, null, new Point3d(0, 0, 0), Section.Mode.Create, false);
                pb.Commit();
            }
            finally
            {
                pb.Destroy();
            }
            foreach (NXObject g in K.GetAllGeometry())
                if (!before.Contains(g.Tag) && g is Curve) result.Add((Curve)g);
            if (result.Count > 0)
            {
                ConvertToFromReferenceBuilder cb = Part.Sketches.CreateConvertToFromReferenceBuilder();
                try
                {
                    foreach (Curve cv in result) cb.InputObjects.Add(cv);
                    cb.OutputState = ConvertToFromReferenceBuilder.OutputType.Reference;
                    cb.Commit();
                }
                catch (Exception e) { Notes.Add("projected curves not converted to reference: " + e.Message); }
                finally { cb.Destroy(); }
            }
            foreach (Curve cv in result)
            {
                var ln = cv as Line;
                var ar = cv as Arc;
                if (ln != null)
                {
                    double ua = U(ln.StartPoint), va = V(ln.StartPoint), ub = U(ln.EndPoint), vb = V(ln.EndPoint);
                    bool vert = Math.Abs(ua - ub) < Eps, hor = Math.Abs(va - vb) < Eps;
                    if (vert || hor)
                        Refs.Add(new SRef { Name = "edge", Rank = 1, Obj = ln, AT = Sketch.AssocType.StartPoint, CP = Sketch.ConstraintPointType.None, LineU = vert, LineV = hor, U = ua, V = va });
                    Refs.Add(new SRef { Name = "edge end", Rank = 1, Obj = ln, AT = Sketch.AssocType.StartPoint, CP = Sketch.ConstraintPointType.StartVertex, IsPoint = true, U = ua, V = va });
                    Refs.Add(new SRef { Name = "edge end", Rank = 1, Obj = ln, AT = Sketch.AssocType.EndPoint, CP = Sketch.ConstraintPointType.EndVertex, IsPoint = true, U = ub, V = vb });
                }
                else if (ar != null)
                {
                    Refs.Add(new SRef { Name = "edge centre", Rank = 1, Obj = ar, AT = Sketch.AssocType.ArcCenter, CP = Sketch.ConstraintPointType.ArcCenter, IsPoint = true, U = U(ar.CenterPoint), V = V(ar.CenterPoint) });
                }
            }
            return result;
        }

        // ------------------------------------------------------------------ constraint primitives

        bool Over()
        {
            K.CalculateStatus();
            int d;
            Sketch.Status st = K.GetStatus(out d);
            return st == Sketch.Status.OverConstrained || st == Sketch.Status.InconsistentlyConstrained;
        }

        bool lastRedundant;

        bool Try(Func<SketchConstraint> make, int cost, string what)
        {
            lastRedundant = false;
            SketchConstraint con;
            try { con = make(); }
            catch (Exception e)
            {
                if (e.Message.IndexOf("already exists", StringComparison.OrdinalIgnoreCase) >= 0) { lastRedundant = true; Redundant++; }
                else Notes.Add(what + ": " + e.Message);
                return false;
            }
            if (con == null) return false;
            if (Over())
            {
                try { K.DeleteObjects(new NXObject[] { con }); } catch (Exception) { }
                Redundant++;
                lastRedundant = true;
                return false;
            }
            Dof -= cost;
            shapeDof -= cost;
            Constraints++;
            return true;
        }

        static Sketch.ConstraintGeometry CG(NXObject o, Sketch.ConstraintPointType t) { return new Sketch.ConstraintGeometry(o, t, 0); }
        static Sketch.ConstraintGeometry CG(GPt p) { return new Sketch.ConstraintGeometry(p.Obj, p.CP, 0); }
        static Sketch.ConstraintGeometry Whole(NXObject o) { return new Sketch.ConstraintGeometry(o, Sketch.ConstraintPointType.None, 0); }

        Sketch.ConstraintGeometryHelp Help(double u, double v)
        {
            var h = new Sketch.ConstraintGeometryHelp();
            h.Type = Sketch.ConstraintGeometryHelpType.Point;
            h.Point = F.At(u, v);
            return h;
        }

        Sketch.DimensionGeometry DG(NXObject o, Sketch.AssocType at, double u, double v)
        {
            var g = new Sketch.DimensionGeometry();
            g.Geometry = o;
            g.AssocType = at;
            g.AssocValue = 0;
            g.HelpPoint = F.At(u, v);
            return g;
        }

        bool Dim(Sketch.ConstraintType type, Sketch.DimensionGeometry a, Sketch.DimensionGeometry b, double tu, double tv, string what, string formula)
        {
            SketchDimensionalConstraint made = null;
            bool ok = Try(() =>
            {
                made = K.CreateDimension(type, a, b, F.At(tu, tv), null) as SketchDimensionalConstraint;
                return made;
            }, 1, what);
            if (ok) { Dims.Add(new DimRec { Con = made, What = what, Formula = formula }); dimCount++; }
            return ok;
        }

        bool DiaDim(Curve arc, bool radius, double cu, double cv, double r, string what, string formula)
        {
            SketchDimensionalConstraint made = null;
            var g = DG(arc, Sketch.AssocType.None, cu + r * 0.7071, cv + r * 0.7071);
            Point3d at = F.At(cu + r + gap, cv + r + gap);
            bool ok = Try(() =>
            {
                made = (radius ? K.CreateRadialDimension(g, at, null) : K.CreateDiameterDimension(g, at, null)) as SketchDimensionalConstraint;
                return made;
            }, 1, what);
            if (ok) { Dims.Add(new DimRec { Con = made, What = what, Formula = formula }); dimCount++; }
            return ok;
        }

        /// <summary>Angle of a line from the u axis (0..180), measured on the side the line points to.
        /// NX picks the measured sector itself, so the variants are tried until the value matches.</summary>
        void AngleToU(Line ln, string what, string formula)
        {
            double ua = U(ln.StartPoint), va = V(ln.StartPoint), ub = U(ln.EndPoint), vb = V(ln.EndPoint);
            double du = ub - ua, dv = vb - va, len = Math.Sqrt(du * du + dv * dv);
            if (Math.Abs(dv) < Eps || Math.Abs(du) < Eps || len < Eps) return;
            if (dv < 0) { du = -du; dv = -dv; }
            double want = Math.Atan2(dv, du) * 180 / Math.PI;
            double t = -va / (vb - va);
            double ui = ua + t * (ub - ua);
            double step = Math.Max(len, gap);
            // NX chooses the measured sector from the geometry; accept the angle itself or, failing
            // that, its supplement (same line, measured on the other side of the axis).
            SketchDimensionalConstraint keep = null;
            bool supplement = false;
            for (int variant = 0; variant < 2 && keep == null; variant++)
            {
                var gAxis = DG(AxU, Sketch.AssocType.None, ui + step, 0);
                var gLine = DG(ln, Sketch.AssocType.None, ui + du / len * step, dv / len * step);
                SketchDimensionalConstraint dc = null;
                try
                {
                    dc = K.CreateDimension(Sketch.ConstraintType.MinorAngularDim, variant == 0 ? gAxis : gLine, variant == 0 ? gLine : gAxis,
                                           F.At(ui + step * 0.8, step * 0.3), null) as SketchDimensionalConstraint;
                }
                catch (Exception) { continue; }
                if (dc == null) continue;
                if (Over())
                {
                    try { K.DeleteObjects(new NXObject[] { dc }); } catch (Exception) { }
                    Redundant++;
                    return;
                }
                double got = dc.AssociatedExpression.Value;
                if (Math.Abs(got - want) < 1e-3) { keep = dc; supplement = false; break; }
                if (Math.Abs(got - (180 - want)) < 1e-3 && keep == null) { keep = dc; supplement = true; if (variant == 0) { continue; } break; }
                try { K.DeleteObjects(new NXObject[] { dc }); } catch (Exception) { }
            }
            if (keep == null)
            {
                Notes.Add(what + ": NX would not measure the angle from the u axis; left free");
                return;
            }
            if (supplement && formula != null) formula = "180-(" + formula + ")";
            if (supplement) what += " (supplement, measured on the other side)";
            Dof -= 1; shapeDof -= 1; Constraints++; dimCount++;
            Dims.Add(new DimRec { Con = keep, What = what, Formula = formula });
        }

        /// <summary>Distance along u (horiz) or v between two points, dimension text placed beside them.</summary>
        bool LinDim(bool horiz, NXObject o1, Sketch.AssocType a1, double u1, double v1, NXObject o2, Sketch.AssocType a2, double u2, double v2, string what, string formula, int side = 1)
        {
            lastRedundant = false;
            if (Math.Abs(horiz ? u1 - u2 : v1 - v2) < Eps) return false;      // never a zero dimension
            double k = 1 + (dimCount % 3) * 0.6;
            double tu, tv;
            if (horiz) { tu = (u1 + u2) / 2; tv = side > 0 ? Math.Max(v1, v2) + gap * k : Math.Min(v1, v2) - gap * k; }
            else { tu = side > 0 ? Math.Max(u1, u2) + gap * k : Math.Min(u1, u2) - gap * k; tv = (v1 + v2) / 2; }
            return Dim(horiz ? Sketch.ConstraintType.HorizontalDim : Sketch.ConstraintType.VerticalDim,
                       DG(o1, a1, u1, v1), DG(o2, a2, u2, v2), tu, tv, what, formula);
        }

        // ------------------------------------------------------------------ positioning

        /// <summary>Fix one coordinate of a point: on an axis or edge if it lies there, otherwise a
        /// dimension from the nearest reference (origin, projected edge, earlier shape).</summary>
        void Place(GPt t, bool horiz, string formula, string what)
        {
            double tc = horiz ? t.U : t.V;
            if (Math.Abs(tc) < Eps && AxU != null)
            {
                DatumAxis ax = horiz ? AxV : AxU;
                if (Try(() => K.CreatePointOnCurveConstraint(CG(t), Whole(ax), Help(t.U, t.V)), 1, what + " on axis")) return;
                if (lastRedundant) return;      // already fixed in this direction
            }
            var cands = new List<KeyValuePair<double, SRef>>();
            foreach (SRef r in Refs)
            {
                bool usable = r.IsPoint || (horiz ? r.LineU : r.LineV);
                if (!usable) continue;
                double d = Math.Abs(tc - (horiz ? r.U : r.V));
                if (d < Eps && r.IsPoint) continue;     // aligned with a point: no zero dimension
                cands.Add(new KeyValuePair<double, SRef>(d, r));
            }
            foreach (var kv in cands.OrderBy(x => Math.Round(x.Key, 6)).ThenBy(x => x.Value.Rank).ThenBy(x => x.Value.IsPoint ? 1 : 0))
            {
                SRef r = kv.Value;
                if (kv.Key < Eps)
                {
                    if (Try(() => K.CreatePointOnCurveConstraint(CG(t), Whole(r.Obj), Help(t.U, t.V)), 1, what + " on " + r.Name)) return;
                    if (lastRedundant) return;
                    continue;
                }
                string fx = null;
                if (formula != null && r.Origin) fx = tc > 0 ? formula : "-(" + formula + ")";
                if (LinDim(horiz, r.Obj, r.AT, r.U, r.V, t.Obj, t.AT, t.U, t.V, what + (horiz ? " (u from " : " (v from ") + r.Name + ")", fx, -1)) return;
                if (lastRedundant) return;
            }
        }

        void PlaceBoth(GPt t, string fu, string fv, string what)
        {
            Place(t, true, fu, what);
            Place(t, false, fv, what);
        }

        // ------------------------------------------------------------------ generic per-shape constraints

        sealed class End { public Curve Cv; public Sketch.ConstraintPointType CP; public Sketch.AssocType AT; public double U, V, TU, TV; }

        List<End> EndsOf(Curve cv)
        {
            var ends = new List<End>();
            var ar = cv as Arc;
            if (ar != null && Math.Abs(ar.EndAngle - ar.StartAngle - 2 * Math.PI) < 1e-9) return ends;   // full circle
            double[] a = CurveUV(cv, 0), b = CurveUV(cv, 1);
            ends.Add(new End { Cv = cv, CP = Sketch.ConstraintPointType.StartVertex, AT = Sketch.AssocType.StartPoint, U = a[0], V = a[1], TU = a[2], TV = a[3] });
            ends.Add(new End { Cv = cv, CP = Sketch.ConstraintPointType.EndVertex, AT = Sketch.AssocType.EndPoint, U = b[0], V = b[1], TU = b[2], TV = b[3] });
            return ends;
        }

        static int CurveDof(Curve cv)
        {
            if (cv is Line) return 4;
            var ar = cv as Arc;
            if (ar != null) return Math.Abs(ar.EndAngle - ar.StartAngle - 2 * Math.PI) < 1e-9 ? 3 : 5;
            return 0;
        }

        /// <summary>Coincident joints, tangency at smooth line/arc joints, horizontal/vertical lines,
        /// lines on axes or projected edges, vertices on axes.</summary>
        void Generic(ShapeRec s)
        {
            var ends = s.Curves.SelectMany(cv => EndsOf(cv)).ToList();
            for (int i = 0; i < ends.Count; i++)
                for (int j = i + 1; j < ends.Count; j++)
                {
                    End a = ends[i], b = ends[j];
                    if (a.Cv == b.Cv || Math.Abs(a.U - b.U) > Eps || Math.Abs(a.V - b.V) > Eps) continue;
                    Try(() => K.CreateCoincidentConstraint(CG(a.Cv, a.CP), CG(b.Cv, b.CP)), 2, s.Label + " joint");
                    bool lineArc = (a.Cv is Line) != (b.Cv is Line);
                    double cross = a.TU * b.TV - a.TV * b.TU;
                    if (lineArc && Math.Abs(cross) < 1e-6)
                        Try(() => K.CreateTangentConstraint(Whole(a.Cv), Help(a.U, a.V), Whole(b.Cv), Help(b.U, b.V)), 1, s.Label + " tangent");
                }
            foreach (Curve cv in s.Curves)
            {
                var ln = cv as Line;
                if (ln == null) continue;
                double ua = U(ln.StartPoint), va = V(ln.StartPoint), ub = U(ln.EndPoint), vb = V(ln.EndPoint);
                if (Math.Abs(va - vb) < Eps) Try(() => K.CreateHorizontalConstraint(Whole(ln)), 1, s.Label + " horizontal");
                else if (Math.Abs(ua - ub) < Eps) Try(() => K.CreateVerticalConstraint(Whole(ln)), 1, s.Label + " vertical");
                // a line on an axis or on a projected edge
                if (AxU != null && Math.Abs(va) < Eps && Math.Abs(vb) < Eps) Try(() => K.CreateCollinearConstraint(Whole(ln), Whole(AxU)), 1, s.Label + " on u axis");
                else if (AxV != null && Math.Abs(ua) < Eps && Math.Abs(ub) < Eps) Try(() => K.CreateCollinearConstraint(Whole(ln), Whole(AxV)), 1, s.Label + " on v axis");
                else
                    foreach (SRef r in Refs.Where(x => x.Rank == 1 && (x.LineU || x.LineV)))
                    {
                        bool on = r.LineU ? (Math.Abs(ua - r.U) < Eps && Math.Abs(ub - r.U) < Eps) : (Math.Abs(va - r.V) < Eps && Math.Abs(vb - r.V) < Eps);
                        if (on) { Try(() => K.CreateCollinearConstraint(Whole(ln), Whole(r.Obj)), 1, s.Label + " on edge"); break; }
                    }
            }
            // vertices lying on an axis
            if (AxU != null)
                foreach (End e in ends)
                {
                    if (Math.Abs(e.V) < Eps) Try(() => K.CreatePointOnCurveConstraint(CG(e.Cv, e.CP), Whole(AxU), Help(e.U, e.V)), 1, s.Label + " vertex on u axis");
                    if (Math.Abs(e.U) < Eps) Try(() => K.CreatePointOnCurveConstraint(CG(e.Cv, e.CP), Whole(AxV), Help(e.U, e.V)), 1, s.Label + " vertex on v axis");
                }
        }

        /// <summary>Safety net: fix whatever is still free by placing every vertex/centre.</summary>
        void Fill(ShapeRec s)
        {
            if (shapeDof <= 0) return;
            foreach (Curve cv in s.Curves)
            {
                foreach (End e in EndsOf(cv))
                {
                    if (shapeDof <= 0) return;
                    PlaceBoth(new GPt(e.Cv, e.CP, e.AT, e.U, e.V), null, null, s.Label + " vertex");
                }
                var ar = cv as Arc;
                if (ar != null && shapeDof > 0)
                    PlaceBoth(new GPt(ar, Sketch.ConstraintPointType.ArcCenter, Sketch.AssocType.ArcCenter, U(ar.CenterPoint), V(ar.CenterPoint)), null, null, s.Label + " centre");
            }
        }

        // ------------------------------------------------------------------ shapes

        public void Constrain(ShapeRec s)
        {
            shapeDof = s.Curves.Sum(cv => CurveDof(cv)) + (s.RefCircle != null ? 3 : 0);
            Dof += shapeDof;
            Generic(s);
            switch (s.Type)
            {
                case "rect": Rect(s); break;
                case "circle": Circle(s); break;
                case "arc": ArcShape(s); break;
                case "polygon": Polygon(s); break;
                case "slot": Slot(s); break;
                default: Chain(s); break;
            }
            Fill(s);
            AddShapeRefs(s);
        }

        void Rect(ShapeRec s)
        {
            Line b = (Line)s.Curves[0], r = (Line)s.Curves[1], t = (Line)s.Curves[2], l = (Line)s.Curves[3];
            if (s.Rotated)
            {
                Try(() => K.CreatePerpendicularConstraint(Whole(b), Whole(r)), 1, s.Label + " square corner");
                Try(() => K.CreateParallelConstraint(Whole(b), Whole(t)), 1, s.Label + " parallel");
                Try(() => K.CreateParallelConstraint(Whole(r), Whole(l)), 1, s.Label + " parallel");
                Dim(Sketch.ConstraintType.ParallelDim, DG(b, Sketch.AssocType.StartPoint, U(b.StartPoint), V(b.StartPoint)), DG(b, Sketch.AssocType.EndPoint, U(b.EndPoint), V(b.EndPoint)),
                    (U(b.StartPoint) + U(b.EndPoint)) / 2, (V(b.StartPoint) + V(b.EndPoint)) / 2 - gap, s.Label + " width", Fx(s, "width"));
                Dim(Sketch.ConstraintType.ParallelDim, DG(r, Sketch.AssocType.StartPoint, U(r.StartPoint), V(r.StartPoint)), DG(r, Sketch.AssocType.EndPoint, U(r.EndPoint), V(r.EndPoint)),
                    (U(r.StartPoint) + U(r.EndPoint)) / 2 + gap, (V(r.StartPoint) + V(r.EndPoint)) / 2, s.Label + " height", Fx(s, "height"));
                if (AxU != null) AngleToU(b, s.Label + " angle", Fx(s, "angle"));
            }
            else
            {
                LinDim(true, b, Sketch.AssocType.StartPoint, U(b.StartPoint), V(b.StartPoint), b, Sketch.AssocType.EndPoint, U(b.EndPoint), V(b.EndPoint), s.Label + " width", Fx(s, "width"), 1);
                LinDim(false, r, Sketch.AssocType.StartPoint, U(r.StartPoint), V(r.StartPoint), r, Sketch.AssocType.EndPoint, U(r.EndPoint), V(r.EndPoint), s.Label + " height", Fx(s, "height"), 1);
            }
            if (s.FromCenter && !s.Rotated)
            {
                // centre position through the midpoints of the top and right edges (symmetric on an axis)
                Place(new GPt(t, Sketch.ConstraintPointType.MidVertex, Sketch.AssocType.Midpoint, s.Center[0], V(t.StartPoint)), true, Fx(s, "cx"), s.Label + " centre");
                Place(new GPt(r, Sketch.ConstraintPointType.MidVertex, Sketch.AssocType.Midpoint, U(r.StartPoint), s.Center[1]), false, Fx(s, "cy"), s.Label + " centre");
            }
            else
            {
                PlaceBoth(new GPt(b, Sketch.ConstraintPointType.StartVertex, Sketch.AssocType.StartPoint, U(b.StartPoint), V(b.StartPoint)), Fx(s, "x0"), Fx(s, "y0"), s.Label + " corner");
            }
        }

        void Circle(ShapeRec s)
        {
            var c = (Arc)s.Curves[0];
            double cu = U(c.CenterPoint), cv = V(c.CenterPoint), r = c.Radius;
            string fd = Fx(s, "diameter") ?? (Fx(s, "radius") != null ? "2*(" + Fx(s, "radius") + ")" : null);
            Arc twin = circlesSoFar.FirstOrDefault(o => Math.Abs(o.Radius - r) < Eps && fd == null);
            bool sized = twin != null && Try(() => K.CreateEqualRadiusConstraint(Whole(c), Whole(twin)), 1, s.Label + " equal radius");
            if (!sized) DiaDim(c, false, cu, cv, r, s.Label + " diameter", fd);
            circlesSoFar.Add(c);
            var centre = new GPt(c, Sketch.ConstraintPointType.ArcCenter, Sketch.AssocType.ArcCenter, cu, cv);
            SRef same = Refs.FirstOrDefault(x => x.Rank == 1 && x.AT == Sketch.AssocType.ArcCenter && Math.Abs(x.U - cu) < Eps && Math.Abs(x.V - cv) < Eps);
            if (same != null && Try(() => K.CreateConcentricConstraint(Whole(c), Whole(same.Obj)), 2, s.Label + " concentric with edge")) return;
            PlaceBoth(centre, Fx(s, "cx"), Fx(s, "cy"), s.Label + " centre");
        }

        void ArcShape(ShapeRec s)
        {
            var a = (Arc)s.Curves[0];
            double cu = U(a.CenterPoint), cv = V(a.CenterPoint);
            DiaDim(a, true, cu, cv, a.Radius, s.Label + " radius", Fx(s, "radius"));
            PlaceBoth(new GPt(a, Sketch.ConstraintPointType.ArcCenter, Sketch.AssocType.ArcCenter, cu, cv), Fx(s, "cx"), Fx(s, "cy"), s.Label + " centre");
            foreach (End e in EndsOf(a))
            {
                if (shapeDof <= 0) break;
                // the coordinate that moves most when the end slides along the arc
                bool horiz = Math.Abs(e.V - cv) > Math.Abs(e.U - cu);
                var gp = new GPt(a, e.CP, e.AT, e.U, e.V);
                Place(gp, horiz, null, s.Label + " end");
                if (lastRedundant || shapeDof <= 0) continue;
            }
        }

        void Polygon(ShapeRec s)
        {
            var lines = s.Curves.Cast<Line>().ToList();
            for (int i = 1; i < lines.Count; i++)
            {
                Line a = lines[0], b = lines[i];
                Try(() => K.CreateEqualLengthConstraint(Whole(a), Whole(b)), 1, s.Label + " equal sides");
            }
            var rc = (Arc)s.RefCircle;
            foreach (Line ln in lines)
            {
                Line l2 = ln;
                Try(() => K.CreatePointOnCurveConstraint(CG(l2, Sketch.ConstraintPointType.StartVertex), Whole(rc), Help(U(l2.StartPoint), V(l2.StartPoint))), 1, s.Label + " vertex on circle");
            }
            double cu = U(rc.CenterPoint), cv = V(rc.CenterPoint);
            bool sized = false;
            if (s.F.ContainsKey("across_flats") || P.Has(s.Spec, "across_flats"))
            {
                if (lines.Count % 2 == 0)
                {
                    Line a = lines[0], o = lines[lines.Count / 2];
                    sized = Dim(Sketch.ConstraintType.PerpendicularDim, DG(a, Sketch.AssocType.None, U(a.StartPoint), V(a.StartPoint)),
                                DG(o, Sketch.AssocType.StartPoint, U(o.StartPoint), V(o.StartPoint)), cu + rc.Radius + gap, cv, s.Label + " across flats", Fx(s, "across_flats"));
                }
            }
            if (!sized)
            {
                string fd = Fx(s, "diameter") ?? (Fx(s, "radius") != null ? "2*(" + Fx(s, "radius") + ")" : null);
                DiaDim(rc, false, cu, cv, rc.Radius, s.Label + " circumscribed diameter", fd);
            }
            PlaceBoth(new GPt(rc, Sketch.ConstraintPointType.ArcCenter, Sketch.AssocType.ArcCenter, cu, cv), Fx(s, "cx"), Fx(s, "cy"), s.Label + " centre");
            if (shapeDof > 0 && AxU != null) AngleToU(lines[0], s.Label + " side angle", null);
        }

        void Slot(ShapeRec s)
        {
            Line l1 = (Line)s.Curves[0], l2 = (Line)s.Curves[1];
            Arc a1 = (Arc)s.Curves[2], a2 = (Arc)s.Curves[3];
            Try(() => K.CreateEqualRadiusConstraint(Whole(a1), Whole(a2)), 1, s.Label + " equal ends");
            double u2 = U(a2.CenterPoint), v2 = V(a2.CenterPoint), u1 = U(a1.CenterPoint), v1 = V(a1.CenterPoint);
            if (!Dim(Sketch.ConstraintType.PerpendicularDim, DG(l1, Sketch.AssocType.None, U(l1.StartPoint), V(l1.StartPoint)),
                     DG(l2, Sketch.AssocType.StartPoint, U(l2.StartPoint), V(l2.StartPoint)), u1 + a1.Radius + gap, v1, s.Label + " width", Fx(s, "width")))
                DiaDim(a1, true, u1, v1, a1.Radius, s.Label + " end radius", Fx(s, "width") != null ? "(" + Fx(s, "width") + ")/2" : null);
            bool hor = Math.Abs(v1 - v2) < Eps, ver = Math.Abs(u1 - u2) < Eps;
            if (hor || ver)
                LinDim(hor, a2, Sketch.AssocType.ArcCenter, u2, v2, a1, Sketch.AssocType.ArcCenter, u1, v1, s.Label + " length", null);
            else
            {
                LinDim(true, a2, Sketch.AssocType.ArcCenter, u2, v2, a1, Sketch.AssocType.ArcCenter, u1, v1, s.Label + " length u", null);
                LinDim(false, a2, Sketch.AssocType.ArcCenter, u2, v2, a1, Sketch.AssocType.ArcCenter, u1, v1, s.Label + " length v", null);
            }
            PlaceBoth(new GPt(a2, Sketch.ConstraintPointType.ArcCenter, Sketch.AssocType.ArcCenter, u2, v2), Fx(s, "u0"), Fx(s, "v0"), s.Label + " start centre");
        }

        /// <summary>Lines and polylines: segment lengths (overall first, then small to large so the
        /// derived one in a closed loop is a middle one), radii from the axis for revolve profiles,
        /// then the position of the vertex nearest to the origin.</summary>
        void Chain(ShapeRec s)
        {
            var lines = s.Curves.OfType<Line>().ToList();
            if (lines.Count == 0) return;
            var pts = lines.SelectMany(l => new[] { new[] { U(l.StartPoint), V(l.StartPoint) }, new[] { U(l.EndPoint), V(l.EndPoint) } }).ToList();
            double spanU = pts.Max(q => q[0]) - pts.Min(q => q[0]), spanV = pts.Max(q => q[1]) - pts.Min(q => q[1]);
            if (Mode == "radial" && Org != null)
            {
                // turned part: every distinct radius from the axis
                var seen = new List<double>();
                foreach (Line ln in lines.Where(l => Math.Abs(U(l.StartPoint) - U(l.EndPoint)) < Eps).OrderBy(l => U(l.StartPoint)))
                {
                    double u = U(ln.StartPoint);
                    if (Math.Abs(u) < Eps || seen.Any(x => Math.Abs(x - u) < Eps)) continue;
                    seen.Add(u);
                    LinDim(true, Org, Sketch.AssocType.None, 0, V(ln.StartPoint), ln, Sketch.AssocType.StartPoint, u, V(ln.StartPoint), s.Label + " radius " + Num(Math.Abs(u)), null);
                }
            }
            Func<Line, double> du = l => Math.Abs(U(l.EndPoint) - U(l.StartPoint));
            Func<Line, double> dv = l => Math.Abs(V(l.EndPoint) - V(l.StartPoint));
            var hor = lines.Where(l => dv(l) < Eps).ToList();
            var ver = lines.Where(l => du(l) < Eps).ToList();
            var slant = lines.Where(l => dv(l) >= Eps && du(l) >= Eps).ToList();
            Func<List<Line>, Func<Line, double>, double, List<Line>> order = (ls, len, span) =>
                ls.Where(l => Math.Abs(len(l) - span) < Eps).Concat(ls.Where(l => Math.Abs(len(l) - span) >= Eps).OrderBy(len)).ToList();
            foreach (Line ln in order(hor, du, spanU))
                LinDim(true, ln, Sketch.AssocType.StartPoint, U(ln.StartPoint), V(ln.StartPoint), ln, Sketch.AssocType.EndPoint, U(ln.EndPoint), V(ln.EndPoint), s.Label + " length " + Num(du(ln)), null);
            foreach (Line ln in order(ver, dv, spanV))
                LinDim(false, ln, Sketch.AssocType.StartPoint, U(ln.StartPoint), V(ln.StartPoint), ln, Sketch.AssocType.EndPoint, U(ln.EndPoint), V(ln.EndPoint), s.Label + " height " + Num(dv(ln)), null);
            foreach (Line ln in slant)
            {
                LinDim(true, ln, Sketch.AssocType.StartPoint, U(ln.StartPoint), V(ln.StartPoint), ln, Sketch.AssocType.EndPoint, U(ln.EndPoint), V(ln.EndPoint), s.Label + " run " + Num(du(ln)), null);
                LinDim(false, ln, Sketch.AssocType.StartPoint, U(ln.StartPoint), V(ln.StartPoint), ln, Sketch.AssocType.EndPoint, U(ln.EndPoint), V(ln.EndPoint), s.Label + " rise " + Num(dv(ln)), null);
            }
            // position of the vertex nearest to the origin
            Line best = null; bool atStart = true; double bd = double.MaxValue;
            foreach (Line ln in lines)
            {
                double d0 = Math.Abs(U(ln.StartPoint)) + Math.Abs(V(ln.StartPoint)), d1 = Math.Abs(U(ln.EndPoint)) + Math.Abs(V(ln.EndPoint));
                if (d0 < bd) { bd = d0; best = ln; atStart = true; }
                if (d1 < bd) { bd = d1; best = ln; atStart = false; }
            }
            Point3d bp = atStart ? best.StartPoint : best.EndPoint;
            PlaceBoth(new GPt(best, atStart ? Sketch.ConstraintPointType.StartVertex : Sketch.ConstraintPointType.EndVertex,
                              atStart ? Sketch.AssocType.StartPoint : Sketch.AssocType.EndPoint, U(bp), V(bp)), null, null, s.Label + " position");
        }

        void AddShapeRefs(ShapeRec s)
        {
            foreach (Curve cv in s.Curves)
            {
                var ln = cv as Line;
                var ar = cv as Arc;
                if (ln != null)
                {
                    double ua = U(ln.StartPoint), va = V(ln.StartPoint), ub = U(ln.EndPoint), vb = V(ln.EndPoint);
                    bool vert = Math.Abs(ua - ub) < Eps, hor = Math.Abs(va - vb) < Eps;
                    if (vert || hor)
                        Refs.Add(new SRef { Name = s.Label + " edge", Rank = 2, Obj = ln, AT = Sketch.AssocType.StartPoint, LineU = vert, LineV = hor, U = ua, V = va });
                }
                else if (ar != null && (s.Type == "circle" || s.Type == "arc"))
                    Refs.Add(new SRef { Name = s.Label + " centre", Rank = 2, Obj = ar, AT = Sketch.AssocType.ArcCenter, CP = Sketch.ConstraintPointType.ArcCenter, IsPoint = true, U = U(ar.CenterPoint), V = V(ar.CenterPoint) });
            }
            if (s.RefCircle != null)
            {
                var rc = (Arc)s.RefCircle;
                Refs.Add(new SRef { Name = s.Label + " centre", Rank = 2, Obj = rc, AT = Sketch.AssocType.ArcCenter, CP = Sketch.ConstraintPointType.ArcCenter, IsPoint = true, U = U(rc.CenterPoint), V = V(rc.CenterPoint) });
            }
        }

        static string Fx(ShapeRec s, string key)
        {
            string f;
            return s.F.TryGetValue(key, out f) ? f : null;
        }

        static string Num(double d) { return Math.Round(d, 4).ToString(CultureInfo.InvariantCulture); }

        // ------------------------------------------------------------------ finish

        /// <summary>Bind formulas to their dimensions; returns the report.</summary>
        public Dictionary<string, object> Finish()
        {
            foreach (DimRec d in Dims.Where(x => x.Formula != null))
            {
                try
                {
                    Expression e = d.Con.AssociatedExpression;
                    double before = e.Value;
                    Part.Expressions.Edit(e, d.Formula);
                    if (Math.Abs(e.Value - before) > 1e-6)
                        Notes.Add(d.What + ": formula " + d.Formula + " = " + Num(e.Value) + " differs from the drawn " + Num(before));
                }
                catch (Exception ex) { Notes.Add(d.What + ": could not bind " + d.Formula + " (" + ex.Message + ")"); }
            }
            K.CalculateStatus();
            int nxDof;
            Sketch.Status st = K.GetStatus(out nxDof);
            var dims = new List<object>();
            foreach (DimRec d in Dims)
            {
                var row = new Dictionary<string, object>();
                try
                {
                    Expression e = d.Con.AssociatedExpression;
                    row["name"] = e.Name;
                    row["value"] = H.R(e.Value);
                    if (d.Formula != null) row["formula"] = d.Formula;
                }
                catch (Exception) { }
                row["what"] = d.What;
                dims.Add(row);
            }
            var r = H.D("status", Dof <= 0 && st != Sketch.Status.OverConstrained ? "fully constrained" : (Dof > 0 ? "under-constrained" : st.ToString()),
                        "dof_left", Math.Max(Dof, 0), "constraints", Constraints - Dims.Count, "dimensions", dims);
            if (Redundant > 0) r["skipped_redundant"] = Redundant;
            if (Notes.Count > 0) r["notes"] = Notes.Take(12).ToList();
            return r;
        }
    }

    public static partial class Ops
    {
        static string FX(object v)
        {
            var s = v as string;
            if (s == null) return null;
            double d;
            s = s.Trim();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? null : s;
        }

        static string FXuv(object v, int i)
        {
            var l = v as IList;
            return l != null && l.Count == 2 ? FX(l[i]) : null;
        }

        /// <summary>Builds the curves of one shape (not yet in the sketch) and records what it is.</summary>
        static ShapeRec BuildShape(Part part, PlaneFrame f, object shapeObj, int index)
        {
            var s = shapeObj as Dictionary<string, object>;
            if (s == null) throw new OpError("BAD_PARAMS", "Each shape must be an object with a \"type\".");
            string type = (P.Str(s, "type") ?? "").ToLowerInvariant();
            var rec = new ShapeRec { Index = index, Spec = s };
            Func<double, double, Point3d> at = (u, v) => f.At(u, v);
            switch (type)
            {
                case "line":
                case "polyline":
                case "polygon_points":
                {
                    rec.Type = type == "line" ? "line" : "polyline";
                    List<double[]> uv;
                    bool closed;
                    if (type == "line")
                    {
                        uv = new List<double[]> { UV(s["start"], "line.start"), UV(s["end"], "line.end") };
                        closed = false;
                    }
                    else
                    {
                        IList pts = P.List(s, "points");
                        if (pts == null || pts.Count < 2) throw new OpError("BAD_PARAMS", "polyline needs at least 2 points.");
                        uv = pts.Cast<object>().Select(x => UV(x, "polyline point")).ToList();
                        closed = P.Bool(s, "closed", true);
                        if (closed && Math.Abs(uv[0][0] - uv[uv.Count - 1][0]) < 1e-9 && Math.Abs(uv[0][1] - uv[uv.Count - 1][1]) < 1e-9)
                            uv.RemoveAt(uv.Count - 1);
                    }
                    int n = closed ? uv.Count : uv.Count - 1;
                    for (int i = 0; i < n; i++)
                    {
                        double[] a = uv[i], b = uv[(i + 1) % uv.Count];
                        if (Math.Abs(a[0] - b[0]) < 1e-12 && Math.Abs(a[1] - b[1]) < 1e-12) continue;
                        rec.Curves.Add(part.Curves.CreateLine(at(a[0], a[1]), at(b[0], b[1])));
                    }
                    break;
                }
                case "rect":
                case "rectangle":
                {
                    rec.Type = "rect";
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
                        rec.FromCenter = true;
                        if (FX(P.Get(s, "width")) != null) rec.F["width"] = FX(P.Get(s, "width"));
                        if (FX(P.Get(s, "height")) != null) rec.F["height"] = FX(P.Get(s, "height"));
                        if (P.Has(s, "center")) { var fu = FXuv(s["center"], 0); var fv = FXuv(s["center"], 1); if (fu != null) rec.F["cx"] = fu; if (fv != null) rec.F["cy"] = fv; }
                    }
                    double ang = ON(s, "angle", 0) * Math.PI / 180;
                    rec.Rotated = Math.Abs(ang) > 1e-9;
                    if (FX(P.Get(s, "angle")) != null) rec.F["angle"] = FX(P.Get(s, "angle"));
                    double cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
                    rec.Center = new[] { cx, cy };
                    rec.Width = x1 - x0; rec.Height = y1 - y0;
                    var corners = new[] { new[] { x0, y0 }, new[] { x1, y0 }, new[] { x1, y1 }, new[] { x0, y1 } }
                        .Select(q => new[]
                        {
                            cx + (q[0] - cx) * Math.Cos(ang) - (q[1] - cy) * Math.Sin(ang),
                            cy + (q[0] - cx) * Math.Sin(ang) + (q[1] - cy) * Math.Cos(ang),
                        }).ToArray();
                    for (int i = 0; i < 4; i++)
                        rec.Curves.Add(part.Curves.CreateLine(at(corners[i][0], corners[i][1]), at(corners[(i + 1) % 4][0], corners[(i + 1) % 4][1])));
                    break;
                }
                case "circle":
                {
                    rec.Type = "circle";
                    double[] cc = P.Has(s, "center") ? UV(s["center"], "center") : new double[] { 0, 0 };
                    double r = P.Has(s, "radius") ? RN(s, "radius") : RN(s, "diameter") / 2;
                    if (FX(P.Get(s, "diameter")) != null) rec.F["diameter"] = FX(P.Get(s, "diameter"));
                    if (FX(P.Get(s, "radius")) != null) rec.F["radius"] = FX(P.Get(s, "radius"));
                    if (P.Has(s, "center")) { var fu = FXuv(s["center"], 0); var fv = FXuv(s["center"], 1); if (fu != null) rec.F["cx"] = fu; if (fv != null) rec.F["cy"] = fv; }
                    rec.Center = cc; rec.Radius = r;
                    rec.Curves.Add(part.Curves.CreateArc(at(cc[0], cc[1]), f.X, f.Y, r, 0, 2 * Math.PI));
                    break;
                }
                case "arc":
                {
                    rec.Type = "arc";
                    if (P.Has(s, "mid") || P.Has(s, "through"))
                    {
                        double[] a = UV(s["start"], "arc.start"), m = UV(P.Get(s, "mid") ?? s["through"], "arc.mid"), b = UV(s["end"], "arc.end");
                        bool flipped;
                        rec.Curves.Add(part.Curves.CreateArc(at(a[0], a[1]), at(m[0], m[1]), at(b[0], b[1]), false, out flipped));
                    }
                    else
                    {
                        double[] cc = UV(s["center"], "arc.center");
                        double r = RN(s, "radius");
                        if (FX(P.Get(s, "radius")) != null) rec.F["radius"] = FX(P.Get(s, "radius"));
                        var fu = FXuv(s["center"], 0); var fv = FXuv(s["center"], 1); if (fu != null) rec.F["cx"] = fu; if (fv != null) rec.F["cy"] = fv;
                        double a0 = ON(s, "start_angle", 0) * Math.PI / 180, a1 = RN(s, "end_angle") * Math.PI / 180;
                        if (a1 < a0) a1 += 2 * Math.PI;
                        rec.Curves.Add(part.Curves.CreateArc(at(cc[0], cc[1]), f.X, f.Y, r, a0, a1));
                    }
                    break;
                }
                case "polygon":
                {
                    rec.Type = "polygon";
                    double[] cc = P.Has(s, "center") ? UV(s["center"], "center") : new double[] { 0, 0 };
                    int n = P.Int(s, "sides", 6);
                    if (n < 3) throw new OpError("BAD_PARAMS", "polygon needs sides >= 3.");
                    double r = P.Has(s, "across_flats") ? RN(s, "across_flats") / 2 / Math.Cos(Math.PI / n)
                             : P.Has(s, "radius") ? RN(s, "radius") : RN(s, "diameter") / 2;
                    foreach (string k in new[] { "across_flats", "diameter", "radius", "angle" })
                        if (FX(P.Get(s, k)) != null) rec.F[k] = FX(P.Get(s, k));
                    if (P.Has(s, "center")) { var fu = FXuv(s["center"], 0); var fv = FXuv(s["center"], 1); if (fu != null) rec.F["cx"] = fu; if (fv != null) rec.F["cy"] = fv; }
                    double a0 = ON(s, "angle", 0) * Math.PI / 180;
                    for (int i = 0; i < n; i++)
                    {
                        double t0 = a0 + 2 * Math.PI * i / n, t1 = a0 + 2 * Math.PI * (i + 1) / n;
                        rec.Curves.Add(part.Curves.CreateLine(at(cc[0] + r * Math.Cos(t0), cc[1] + r * Math.Sin(t0)),
                                                              at(cc[0] + r * Math.Cos(t1), cc[1] + r * Math.Sin(t1))));
                    }
                    rec.Center = cc; rec.Radius = r;
                    rec.RefCircle = part.Curves.CreateArc(at(cc[0], cc[1]), f.X, f.Y, r, 0, 2 * Math.PI);
                    break;
                }
                case "slot":
                {
                    rec.Type = "slot";
                    double[] a = UV(s["start"], "slot.start"), b = UV(s["end"], "slot.end");
                    double r = RN(s, "width") / 2;
                    if (FX(P.Get(s, "width")) != null) rec.F["width"] = FX(P.Get(s, "width"));
                    var fu = FXuv(s["start"], 0); var fv = FXuv(s["start"], 1); if (fu != null) rec.F["u0"] = fu; if (fv != null) rec.F["v0"] = fv;
                    double dx = b[0] - a[0], dy = b[1] - a[1], len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 1e-9) throw new OpError("BAD_PARAMS", "slot start and end coincide; use a circle.");
                    double nx = -dy / len * r, ny = dx / len * r;
                    double th = Math.Atan2(dy, dx);
                    rec.Curves.Add(part.Curves.CreateLine(at(a[0] + nx, a[1] + ny), at(b[0] + nx, b[1] + ny)));
                    rec.Curves.Add(part.Curves.CreateLine(at(b[0] - nx, b[1] - ny), at(a[0] - nx, a[1] - ny)));
                    rec.Curves.Add(part.Curves.CreateArc(at(b[0], b[1]), f.X, f.Y, r, th - Math.PI / 2, th + Math.PI / 2));
                    rec.Curves.Add(part.Curves.CreateArc(at(a[0], a[1]), f.X, f.Y, r, th + Math.PI / 2, th + 3 * Math.PI / 2));
                    break;
                }
                default:
                    throw new OpError("BAD_PARAMS", "Unknown shape type '" + type + "'. Use line, polyline, rect, circle, arc, polygon, slot.");
            }
            rec.Label = (P.Str(s, "name") ?? rec.Type) + (P.Has(s, "name") ? "" : (index + 1).ToString(CultureInfo.InvariantCulture));
            return rec;
        }

        /// <summary>Edges to project into a new sketch: "face" (edges of the sketch face), an edge spec,
        /// or none. Default: the sketch face's edges when the sketch sits on a face.</summary>
        static List<Edge> ReferenceEdges(Ctx c, PlaneFrame f, object spec)
        {
            if (spec == null) spec = f.Face != null ? (object)"face" : "none";
            var s = spec as string;
            if (s != null)
            {
                string t = s.Trim().ToLowerInvariant();
                if (t == "none" || t == "" || t == "false") return new List<Edge>();
                if (t == "face")
                {
                    if (f.Face == null) throw new OpError("BAD_PARAMS", "references \"face\" needs a sketch plane on a face ({\"face\": ...}).");
                    return f.Face.GetEdges().ToList();
                }
            }
            if (spec is bool) return (bool)spec && f.Face != null ? f.Face.GetEdges().ToList() : new List<Edge>();
            return H.Edges(c, spec, null);
        }
    }
}
