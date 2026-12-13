// Part files: status, create, open, save, close, list, export. C# 5 syntax only.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NXOpen;
using NXOpen.UF;
using NxMcp;

namespace NxMcpOps
{
    public static partial class Ops
    {
        static Dictionary<string, object> PartDict(BasePart part)
        {
            var d = H.D("name", part.Leaf, "path", part.FullPath, "units", part.PartUnits == BasePart.Units.Inches ? "inch" : "mm");
            try { d["modified"] = part.IsModified; } catch (Exception) { }
            Session s = Session.GetSession();
            d["display"] = s.Parts.Display != null && s.Parts.Display.Tag == part.Tag;
            d["work"] = s.Parts.Work != null && s.Parts.Work.Tag == part.Tag;
            return d;
        }

        [Op(Undo = false, Doc = "Session state: NX version, work part, units, counts.")]
        public static object status(Ctx c, Dictionary<string, object> p)
        {
            var r = new Dictionary<string, object>();
            try { r["nx_version"] = c.Session.GetEnvironmentVariableValue("UGII_VERSION"); } catch (Exception) { }
            r["default_dir"] = c.DefaultDir;
            Part work = c.Session.Parts.Work;
            if (work == null)
            {
                r["work_part"] = null;
                r["units"] = null;
            }
            else
            {
                r["work_part"] = PartDict(work);
                r["units"] = H.Units(work);
                r["solids"] = H.Solids(work).Count;
                r["features"] = work.Features.ToArray().Length;
            }
            r["open_parts"] = c.Session.Parts.ToArray().Length;
            return r;
        }

        [Op(Undo = false, Doc = "Create a new part (saved immediately) and make it the work part.")]
        public static object new_part(Ctx c, Dictionary<string, object> p)
        {
            c.ResetUndo = true;  // NX drops its undo history here
            string path = H.ResolvePath(c, P.ReqStr(p, "path"), ".prt");
            string units = (P.Str(p, "units") ?? "mm").ToLowerInvariant();
            if (units != "mm" && units != "inch") throw new OpError("BAD_PARAMS", "units must be mm or inch.");
            if (File.Exists(path) && !P.Bool(p, "overwrite", false))
                throw new OpError("FILE_EXISTS", "File already exists: " + path, "Pick another path, open it with nx_open_part, or pass overwrite=true.");
            foreach (BasePart open in c.Session.Parts.ToArray())
            {
                if (string.Equals(open.FullPath, path, StringComparison.OrdinalIgnoreCase))
                    throw new OpError("FILE_OPEN", "A part with this path is open in NX: " + path);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path)) File.Delete(path);
            Part part = null;
            FileNew b = c.Session.Parts.FileNew();
            try
            {
                b.TemplateFileName = units == "mm" ? "model-plain-1-mm-template.prt" : "model-plain-1-inch-template.prt";
                b.UseBlankTemplate = false;
                b.ApplicationName = "ModelTemplate";
                b.Units = units == "mm" ? Part.Units.Millimeters : Part.Units.Inches;
                b.TemplatePresentationName = "Model";
                b.NewFileName = path;
                b.MasterFileName = "";
                b.MakeDisplayedPart = true;
                b.DisplayPartOption = DisplayPartOption.AllowAdditional;
                part = b.Commit() as Part;
            }
            catch (Exception e)
            {
                c.Warn("template not used (" + e.Message + "); created a blank part");
                part = null;
            }
            finally
            {
                b.Destroy();
            }
            if (part == null)
            {
                part = c.Session.Parts.NewDisplay(path, units == "mm" ? Part.Units.Millimeters : Part.Units.Inches);
            }
            try { c.Session.ApplicationSwitchImmediate("UG_APP_MODELING"); } catch (Exception) { }
            part = c.Session.Parts.Work ?? part;
            part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False);
            return H.D("created", PartDict(part));
        }

        static BasePart FindOpenPart(Ctx c, string spec)
        {
            foreach (BasePart bp in c.Session.Parts.ToArray())
            {
                if (string.Equals(bp.Leaf, spec, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(bp.FullPath, spec, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(bp.FullPath), spec, StringComparison.OrdinalIgnoreCase))
                    return bp;
            }
            return null;
        }

        [Op(Undo = false, Doc = "Open a part (or switch to it if already open) and make it the displayed/work part.")]
        public static object open_part(Ctx c, Dictionary<string, object> p)
        {
            c.ResetUndo = true;  // NX drops its undo history here
            string spec = P.ReqStr(p, "path");
            BasePart open = FindOpenPart(c, spec);
            string path = open != null ? open.FullPath : H.ResolvePath(c, spec, ".prt");
            if (open == null) open = FindOpenPart(c, path);
            PartLoadStatus st;
            if (open != null)
            {
                c.Session.Parts.SetActiveDisplay(open, DisplayPartOption.AllowAdditional, PartDisplayPartWorkPartOption.UseLast, out st);
            }
            else
            {
                if (!File.Exists(path)) throw new OpError("FILE_NOT_FOUND", "No such part file: " + path);
                open = c.Session.Parts.OpenActiveDisplay(path, DisplayPartOption.AllowAdditional, out st);
            }
            if (st != null) st.Dispose();
            try { c.Session.ApplicationSwitchImmediate("UG_APP_MODELING"); } catch (Exception) { }
            return H.D("opened", PartDict(c.Session.Parts.Work ?? open));
        }

        [Op(Undo = false, Doc = "Save the work part, or save it under a new path (save_as).")]
        public static object save_part(Ctx c, Dictionary<string, object> p)
        {
            c.ResetUndo = true;  // NX drops its undo history here
            Part part = H.Work();
            PartSaveStatus st;
            if (P.Has(p, "save_as"))
            {
                string path = H.ResolvePath(c, P.Str(p, "save_as"), ".prt");
                if (File.Exists(path) && !P.Bool(p, "overwrite", false))
                    throw new OpError("FILE_EXISTS", "File already exists: " + path, "Pass overwrite=true to replace it.");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                st = part.SaveAs(path);
            }
            else
            {
                st = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False);
            }
            int unsaved = 0;
            try { unsaved = st.NumberUnsavedParts; } catch (Exception) { }
            st.Dispose();
            if (unsaved > 0) throw new OpError("SAVE_FAILED", unsaved + " part(s) were not saved.");
            return H.D("saved", PartDict(part), "note", "NX clears its undo history on save: earlier steps can no longer be undone.");
        }

        [Op(Undo = false, Doc = "Close a part. save=true saves first; save=false discards unsaved changes.")]
        public static object close_part(Ctx c, Dictionary<string, object> p)
        {
            c.ResetUndo = true;  // NX drops its undo history here
            if (!P.Has(p, "save")) throw new OpError("BAD_PARAMS", "save (true/false) is required so that nothing is lost by accident.");
            BasePart part = P.Has(p, "part") ? FindOpenPart(c, P.Str(p, "part")) : c.Session.Parts.Work;
            if (part == null) throw new OpError("NOT_FOUND", "No such open part.");
            var info = PartDict(part);
            if (P.Bool(p, "save", true))
            {
                PartSaveStatus st = part.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False);
                st.Dispose();
            }
            part.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, null);
            var r = H.D("closed", info);
            if (c.Session.Parts.Work != null) r["work_part"] = PartDict(c.Session.Parts.Work);
            return r;
        }

        [Op(Undo = false, Doc = "Parts open in this NX session.")]
        public static object list_parts(Ctx c, Dictionary<string, object> p)
        {
            return H.D("parts", c.Session.Parts.ToArray().Select(x => (object)PartDict(x)).ToList());
        }

        [Op(Undo = false, Doc = "Export STEP (.stp/.step), Parasolid (.x_t) or STL (.stl).")]
        public static object export(Ctx c, Dictionary<string, object> p)
        {
            Part part = H.Work();
            string path = H.ResolvePath(c, P.ReqStr(p, "path"), null);
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (File.Exists(path) && !P.Bool(p, "overwrite", true))
                throw new OpError("FILE_EXISTS", "File exists: " + path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            List<Body> bodies = P.Has(p, "bodies") ? H.Bodies(c, p["bodies"]) : H.Solids(part);
            if (bodies.Count == 0) throw new OpError("NO_BODY", "Nothing to export: no solid bodies.");
            if (File.Exists(path)) File.Delete(path);
            if (ext == ".stp" || ext == ".step")
            {
                if (string.IsNullOrEmpty(part.FullPath) || !File.Exists(part.FullPath))
                    throw new OpError("NOT_SAVED", "Save the part once before exporting STEP.");
                StepCreator b = c.Session.DexManager.CreateStepCreator();
                try
                {
                    b.ExportAs = StepCreator.ExportAsOption.Ap214;
                    b.InputFile = part.FullPath;
                    b.OutputFile = path;
                    b.LayerMask = "1-256";
                    b.ObjectTypes.Solids = true;
                    b.ObjectTypes.Surfaces = true;
                    b.ProcessHoldFlag = true;
                    b.Commit();
                }
                finally
                {
                    b.Destroy();
                }
            }
            else if (ext == ".x_t" || ext == ".xmt_txt")
            {
                c.UF.Ps.ExportData(bodies.Select(b => b.Tag).ToArray(), path);
            }
            else if (ext == ".stl")
            {
                double tol = P.Num(p, "tolerance", 0.02);
                IntPtr handle;
                c.UF.Std.OpenBinaryStlFile(path, false, "NX MCP export", out handle);
                try
                {
                    foreach (Body b in bodies)
                    {
                        int nerr;
                        UFStd.StlError[] errs;
                        c.UF.Std.PutSolidInStlFile(handle, Tag.Null, b.Tag, 0.0, 0.0, tol, out nerr, out errs);
                        if (nerr > 0) c.Warn("STL: " + nerr + " facet errors on " + H.BodyLabel(b));
                    }
                }
                finally
                {
                    c.UF.Std.CloseStlFile(handle);
                }
            }
            else throw new OpError("BAD_PARAMS", "Unsupported export type '" + ext + "'. Use .stp/.step, .x_t or .stl.");
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                throw new OpError("EXPORT_FAILED", "The exporter produced no file: " + path);
            if (part.IsModified && (ext == ".stp" || ext == ".step"))
                c.Warn("The part has unsaved changes; STEP is translated from the part file, so save first if the export looks old.");
            return H.D("path", path, "bytes", new FileInfo(path).Length, "bodies", bodies.Count);
        }
    }
}
