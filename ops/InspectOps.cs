// Inspection, measurement, screenshots, view and display. C# 5 syntax only.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NXOpen;
using NXOpen.Features;
using NxMcp;

namespace NxMcpOps
{
    public static partial class Ops
    {
        [Op(Undo = false, Doc = "Feature tree, bodies (bbox, volume), sketches and user expressions.")]
        public static object model_info(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            var r = H.D("part", part.Leaf, "units", H.Units(part));
            if (P.Bool(p, "features", true))
            {
                var feats = new List<object>();
                int i = 0;
                foreach (Feature f in part.Features.ToArray())
                {
                    var d = H.D("i", i++, "feature", H.SafeDisplayName(f), "id", f.JournalIdentifier);
                    string n = H.SafeName(f);
                    if (n != "") d["name"] = n;
                    try { d["type"] = f.FeatureType; } catch (Exception) { }
                    try { if (f.Suppressed) d["suppressed"] = true; } catch (Exception) { }
                    feats.Add(d);
                }
                r["features"] = feats;
            }
            bool mass = P.Bool(p, "mass", true);
            r["solids"] = H.Solids(part).Select(b => (object)H.BodySummary(part, b, mass)).ToList();
            var sheets = part.Bodies.ToArray().Where(b => !b.IsSolidBody).ToList();
            if (sheets.Count > 0) r["sheets"] = sheets.Select(b => (object)H.BodySummary(part, b, false)).ToList();
            r["sketches"] = part.Sketches.ToArray().Select(k => (object)(H.SafeName(k) != "" ? H.SafeName(k) : k.JournalIdentifier)).ToList();
            r["expressions"] = part.Expressions.ToArray()
                .Where(e => !System.Text.RegularExpressions.Regex.IsMatch(e.Name, @"^p\d+$"))
                .Select(e => (object)(e.Name + " = " + e.RightHandSide)).ToList();
            return r;
        }

        [Op(Undo = false, Doc = "Faces and/or edges of a body with geometry, optionally filtered by selection specs.")]
        public static object describe_body(Ctx c, Dictionary<string, object> p)
        {
            Body b = H.Body(c, P.Get(p, "body"));
            int limit = P.Int(p, "limit", 150);
            var r = H.D("body", H.BodyLabel(b));
            object fs = P.Get(p, "faces");
            object es = P.Get(p, "edges");
            if (fs == null && es == null) { fs = "all"; es = "all"; }
            if (fs != null && !(fs is bool && !(bool)fs))
            {
                List<FaceInfo> faces = H.SelectFaces(b, fs is bool ? "all" : fs);
                r["face_count"] = faces.Count;
                r["faces"] = faces.Take(limit).Select(f => (object)H.FaceDict(f)).ToList();
            }
            if (es != null && !(es is bool && !(bool)es))
            {
                List<EdgeInfo> edges = H.SelectEdges(b, es is bool ? "all" : es);
                r["edge_count"] = edges.Count;
                r["edges"] = edges.Take(limit).Select(e => (object)H.EdgeDict(e)).ToList();
            }
            return r;
        }

        [Op(Undo = false, Doc = "Volume, area, centroid, bbox and (with density g/cm3) mass of bodies.")]
        public static object measure(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            List<Body> bodies = H.Bodies(c, P.Get(p, "bodies") ?? P.Get(p, "body"));
            bodies = bodies.Where(b => b.IsSolidBody).ToList();
            if (bodies.Count == 0) throw new OpError("NO_BODY", "No solid bodies to measure.");
            Dictionary<string, object> m = H.MassProps(part, bodies);
            var r = H.D("bodies", bodies.Select(H.BodyLabel).ToList(), "units", H.Units(part));
            foreach (var kv in m) r[kv.Key] = kv.Value;
            double[] box = null;
            foreach (Body b in bodies)
            {
                double[] bb = H.BBox(b);
                if (box == null) box = bb;
                else
                {
                    for (int i = 0; i < 3; i++) box[i] = Math.Min(box[i], bb[i]);
                    for (int i = 3; i < 6; i++) box[i] = Math.Max(box[i], bb[i]);
                }
            }
            r["bbox"] = H.R(box);
            r["size"] = new[] { H.R(box[3] - box[0]), H.R(box[4] - box[1]), H.R(box[5] - box[2]) };
            if (P.Has(p, "density"))
            {
                double rho = P.ReqNum(p, "density");
                double v = (double)m["volume"];
                double cm3 = part.PartUnits == BasePart.Units.Inches ? v * 16.387064 : v / 1000.0;
                r["density_g_cm3"] = rho;
                r["volume_cm3"] = H.R(cm3);
                r["mass_g"] = H.R(cm3 * rho);
            }
            return r;
        }

        static readonly Dictionary<string, View.Canned> Canned = new Dictionary<string, View.Canned>
        {
            { "iso", View.Canned.Isometric }, { "isometric", View.Canned.Isometric }, { "trimetric", View.Canned.Trimetric },
            { "top", View.Canned.Top }, { "bottom", View.Canned.Bottom }, { "front", View.Canned.Front },
            { "back", View.Canned.Back }, { "left", View.Canned.Left }, { "right", View.Canned.Right },
        };

        static string Orient(Ctx c, View v, object spec)
        {
            string s = spec as string;
            if (s != null)
            {
                string key = s.Trim().ToLowerInvariant();
                if (!Canned.ContainsKey(key)) throw new OpError("BAD_PARAMS", "Unknown view '" + s + "'. Use iso, trimetric, top, bottom, front, back, left, right or {\"dir\":[..],\"up\":[..]}.");
                v.Orient(Canned[key], View.ScaleAdjustment.Fit);
                return key;
            }
            var d = spec as Dictionary<string, object>;
            if (d == null) throw new OpError("BAD_PARAMS", "A view is a name or {\"dir\": [x,y,z], \"up\": [x,y,z]}.");
            // dir: direction from the model towards the viewer
            Vector3d z = H.Dir(d["dir"], "dir");
            Vector3d up = P.Has(d, "up") ? H.Dir(d["up"], "up") : (Math.Abs(z.Z) > 0.95 ? H.V(0, 1, 0) : H.V(0, 0, 1));
            Vector3d x = H.Unit(H.Cross(up, z));
            Vector3d y = H.Cross(z, x);
            var m = new Matrix3x3 { Xx = x.X, Xy = x.Y, Xz = x.Z, Yx = y.X, Yy = y.Y, Yz = y.Z, Zx = z.X, Zy = z.Y, Zz = z.Z };
            v.Orient(m);
            v.Fit();
            return "custom";
        }

        static View.RenderingStyleType Style(string s)
        {
            switch ((s ?? "shaded_edges").ToLowerInvariant())
            {
                case "shaded": return View.RenderingStyleType.Shaded;
                case "shaded_edges":
                case "shaded_with_edges": return View.RenderingStyleType.ShadedWithEdges;
                case "wireframe": return View.RenderingStyleType.WireframeWithDimEdges;
                case "hidden": return View.RenderingStyleType.WireframeWithHiddenEdges;
                case "studio": return View.RenderingStyleType.Studio;
            }
            throw new OpError("BAD_PARAMS", "style must be shaded, shaded_edges, wireframe, hidden or studio.");
        }

        [Op(Undo = false, Doc = "PNG screenshots of the graphics window in one or more views.")]
        public static object screenshot(Ctx c, Dictionary<string, object> p)
        {
            Part display = c.Session.Parts.Display;
            if (display == null) throw new OpError("NO_WORK_PART", "No displayed part.");
            View v = display.ModelingViews.WorkView;
            IList views = P.List(p, "views") ?? new object[] { "iso" };
            string folder = P.Has(p, "folder") ? H.ResolvePath(c, P.Str(p, "folder"), null) : Path.Combine(c.StateDir, "screenshots");
            Directory.CreateDirectory(folder);
            if (P.Has(p, "style")) v.RenderingStyle = Style(P.Str(p, "style"));
            string stamp = DateTime.Now.ToString("HHmmss_fff");
            var files = new List<object>();
            int i = 0;
            foreach (object spec in views)
            {
                string label = Orient(c, v, spec);
                if (P.Bool(p, "fit", true)) v.Fit();
                string file = Path.Combine(folder, "nx_" + stamp + "_" + (i++) + "_" + label + ".png");
                NXOpen.Gateway.ImageExportBuilder b = NXOpen.UI.GetUI().CreateImageExportBuilder();
                try
                {
                    b.RegionMode = false;
                    b.FileFormat = NXOpen.Gateway.ImageExportBuilder.FileFormats.Png;
                    b.FileName = file;
                    b.BackgroundOption = NXOpen.Gateway.ImageExportBuilder.BackgroundOptions.CustomColor;
                    b.SetCustomBackgroundColor(new[] { 1.0, 1.0, 1.0 });
                    b.EnhanceEdges = true;
                    b.Commit();
                }
                finally
                {
                    b.Destroy();
                }
                files.Add(H.D("view", label, "path", file));
            }
            return H.D("images", files);
        }

        [Op(Undo = false, Doc = "Orient/fit the work view and set the rendering style.")]
        public static object view(Ctx c, Dictionary<string, object> p)
        {
            Part display = c.Session.Parts.Display;
            if (display == null) throw new OpError("NO_WORK_PART", "No displayed part.");
            View v = display.ModelingViews.WorkView;
            string label = null;
            if (P.Has(p, "orient")) label = Orient(c, v, p["orient"]);
            if (P.Has(p, "style")) v.RenderingStyle = Style(P.Str(p, "style"));
            if (P.Bool(p, "fit", true)) v.Fit();
            return H.D("view", label ?? "unchanged", "style", v.RenderingStyle.ToString());
        }

        static List<DisplayableObject> DisplayTargets(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            var list = new List<DisplayableObject>();
            if (P.Has(p, "bodies")) list.AddRange(H.Bodies(c, p["bodies"]).Cast<DisplayableObject>());
            if (P.Has(p, "features"))
            {
                foreach (Feature f in H.Features(c, p["features"]))
                {
                    try { list.AddRange(f.GetBodies().Cast<DisplayableObject>()); } catch (Exception) { }
                    try { list.AddRange(f.GetEntities().OfType<DisplayableObject>()); } catch (Exception) { }
                }
            }
            if (P.Has(p, "sketches"))
            {
                object s = p["sketches"];
                IEnumerable<Sketch> ks = (s is string && ((string)s).ToLowerInvariant() == "all")
                    ? part.Sketches.ToArray()
                    : P.AsList(s).Cast<object>().Select(x => H.Sketch(c, x));
                list.AddRange(ks.Cast<DisplayableObject>());
            }
            if (P.Bool(p, "datums", false))
            {
                list.AddRange(part.Datums.ToArray().OfType<DisplayableObject>());
            }
            return list.GroupBy(x => x.Tag).Select(g => g.First()).ToList();
        }

        [Op(Doc = "Color, translucency, hide or show bodies, features' bodies, sketches, datums.")]
        public static object display(Ctx c, Dictionary<string, object> p)
        {
            List<DisplayableObject> objs = DisplayTargets(c, p);
            if (objs.Count == 0) throw new OpError("EMPTY_SELECTION", "Nothing selected: give bodies, features, sketches (\"all\") or datums=true.");
            var done = new List<string>();
            if (P.Has(p, "hide") && P.Bool(p, "hide", false))
            {
                c.Session.DisplayManager.BlankObjects(objs.ToArray());
                done.Add("hidden");
            }
            if (P.Has(p, "show") && P.Bool(p, "show", false))
            {
                c.Session.DisplayManager.UnblankObjects(objs.ToArray());
                done.Add("shown");
            }
            if (P.Has(p, "color") || P.Has(p, "translucency"))
            {
                DisplayModification dm = c.Session.DisplayManager.NewDisplayModification();
                try
                {
                    dm.ApplyToAllFaces = true;
                    if (P.Has(p, "color")) dm.NewColor = H.ColorIndex(p["color"]);
                    if (P.Has(p, "translucency")) dm.NewTranslucency = P.Int(p, "translucency", 0);
                    dm.Apply(objs.ToArray());
                }
                finally
                {
                    dm.Dispose();
                }
                done.Add("styled");
            }
            return H.D("objects", objs.Count, "done", done);
        }
    }
}
