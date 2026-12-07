using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace AlliePack
{
    /// <summary>
    /// WXS post-processing for features WixSharp has no first-class model for:
    /// the Finish-page launch checkbox, programs run after install, install-time XML
    /// edits, file associations, prerequisite checks, and standard-UI artwork.  Actions reference installed files by File Id;
    /// <see cref="InstallerBuilder"/> pins those Ids before the source is generated.
    /// </summary>
    internal class InstallerExtras
    {
        static readonly XNamespace Wix  = "http://wixtoolset.org/schemas/v4/wxs";
        static readonly XNamespace Util = "http://wixtoolset.org/schemas/v4/wxs/util";

        public (string FileId, string Text, string? Args, bool Checked)? LaunchOnExit { get; set; }
        public List<(string FileId, string? Args, string Condition)> RunAfterInstall { get; } = new();
        // Condition null: the default, see DefaultCustomActionCondition.
        public List<(string FileId, string? Args, string After, string? Condition, bool Elevated, bool IgnoreExitCode)> CustomActions { get; } = new();
        public List<(string FileId, string Path, string? Name, string Value)> XmlEdits { get; } = new();
        public List<FileAssociation> FileAssociations { get; } = new();
        // File is the anchor path as written in the config; it is used only to name the entry in errors.
        public List<(string FileId, string SourceName, string DestinationName, string File)> CopyFiles { get; } = new();
        public List<RequirementConfig> Requirements { get; } = new();
        // FeatureId is read when the source has been generated: WixSharp assigns it then.
        public List<(System.Func<string> FeatureId, string File)> OptionalFeatures { get; } = new();
        public string? BannerBmp { get; set; }
        public string? DialogBmp { get; set; }

        public bool HasAny =>
            LaunchOnExit != null || RunAfterInstall.Any() || CustomActions.Any() || XmlEdits.Any() || FileAssociations.Any() || CopyFiles.Any()
            || Requirements.Any() || OptionalFeatures.Any() || BannerBmp != null || DialogBmp != null;

        public void Apply(XDocument doc)
        {
            var package = doc.Descendants(Wix + "Package").FirstOrDefault();
            if (package == null) return;

            for (int i = 0; i < Requirements.Count; i++)
                AddRequirement(package, Requirements[i], i + 1);
            for (int i = 0; i < OptionalFeatures.Count; i++)
                AddOnlyIf(doc, package, OptionalFeatures[i].FeatureId(), OptionalFeatures[i].File, i + 1);

            if (BannerBmp != null) AddWixVariable(package, "WixUIBannerBmp", BannerBmp);
            if (DialogBmp != null) AddWixVariable(package, "WixUIDialogBmp", DialogBmp);

            if (LaunchOnExit is { } launch)
            {
                var (fileId, text, args, isChecked) = launch;
                // WixUI's ExitDialog shows its optional checkbox whenever this text
                // property is set (and the product was not already installed).
                package.Add(new XElement(Wix + "Property",
                    new XAttribute("Id", "WIXUI_EXITDIALOGOPTIONALCHECKBOXTEXT"),
                    new XAttribute("Value", text)));
                if (isChecked)
                    package.Add(new XElement(Wix + "Property",
                        new XAttribute("Id", "WIXUI_EXITDIALOGOPTIONALCHECKBOX"),
                        new XAttribute("Value", "1")));

                package.Add(ExeAction("apLaunchOnExit", fileId, args));

                // Runs in the UI process, so the app starts as the interactive user.
                GetOrAdd(package, "UI").Add(new XElement(Wix + "Publish",
                    new XAttribute("Dialog",    "ExitDialog"),
                    new XAttribute("Control",   "Finish"),
                    new XAttribute("Event",     "DoAction"),
                    new XAttribute("Value",     "apLaunchOnExit"),
                    new XAttribute("Condition", "WIXUI_EXITDIALOGOPTIONALCHECKBOX = 1 AND NOT Installed")));
            }

            for (int i = 0; i < CustomActions.Count; i++)
            {
                var ca = CustomActions[i];
                string id = "apCustomAction" + (i + 1);
                // Deferred: runs in the install script, between InstallInitialize and InstallFinalize,
                // and is waited for.  Impersonate="no" runs it as LocalSystem in a per-machine install.
                package.Add(new XElement(Wix + "CustomAction",
                    new XAttribute("Id", id),
                    new XAttribute("FileRef", ca.FileId),
                    new XAttribute("ExeCommand", ca.Args ?? string.Empty),
                    new XAttribute("Execute", "deferred"),
                    new XAttribute("Impersonate", ca.Elevated ? "no" : "yes"),
                    new XAttribute("Return", ca.IgnoreExitCode ? "ignore" : "check")));
                GetOrAdd(package, "InstallExecuteSequence").Add(new XElement(Wix + "Custom",
                    new XAttribute("Action", id),
                    new XAttribute("After", ca.After),
                    new XAttribute("Condition", CustomActionCondition(
                        ca.Condition, (string?)FindFile(doc, ca.FileId)?.Parent?.Attribute("Id")))));
            }

            string after = "InstallFinalize";
            for (int i = 0; i < RunAfterInstall.Count; i++)
            {
                var (fileId, args, condition) = RunAfterInstall[i];
                string id = "apRunAfterInstall" + (i + 1);
                package.Add(ExeAction(id, fileId, args));

                var custom = new XElement(Wix + "Custom",
                    new XAttribute("Action", id),
                    new XAttribute("After", after));
                if (!string.IsNullOrWhiteSpace(condition))
                    custom.Add(new XAttribute("Condition", condition));
                GetOrAdd(package, "InstallExecuteSequence").Add(custom);
                after = id;
            }

            for (int i = 0; i < XmlEdits.Count; i++)
            {
                var (fileId, path, name, value) = XmlEdits[i];
                var file = FindFile(doc, fileId);
                // The edit belongs to the component that installs the file, so it is
                // applied whenever that file is (re)installed.
                var component = file?.Parent;
                if (component == null) continue;

                var xmlFile = new XElement(Util + "XmlFile",
                    new XAttribute("Id", "apXmlEdit" + (i + 1)),
                    new XAttribute("File", $"[#{fileId}]"),
                    new XAttribute("ElementPath", path),
                    new XAttribute("Action", "setValue"),
                    new XAttribute("Value", value),
                    new XAttribute("Sequence", i + 1));
                if (!string.IsNullOrEmpty(name))
                    xmlFile.Add(new XAttribute("Name", name));
                component.Add(xmlFile);
            }

            // Resolve every anchor's directory first.  Two different anchors in one directory
            // with the same destinationName would emit two copy/remove pairs for one target
            // file, so the collision is keyed on the resolved directory, not the anchor path.
            var copyTargets = new List<(XElement Component, string DirId)>();
            var destinations = new Dictionary<string, int>(System.StringComparer.Ordinal);
            for (int i = 0; i < CopyFiles.Count; i++)
            {
                var (fileId, sourceName, destinationName, file) = CopyFiles[i];
                var component = FindFile(doc, fileId)?.Parent;
                string? dirId = component == null ? null : DirectoryIdOf(component);
                if (component == null || dirId == null)
                    throw new System.InvalidOperationException(
                        $"copyFiles '{destinationName}': cannot find the directory of the component that installs file Id '{fileId}'.");

                // Directory Ids are case-sensitive; file names are not.
                string key = dirId + "|" + destinationName.ToUpperInvariant();
                if (destinations.TryGetValue(key, out int first))
                {
                    var prior = CopyFiles[first];
                    throw new System.InvalidOperationException(
                        $"copyFiles: destinationName '{destinationName}' is declared more than once in directory '{dirId}': " +
                        $"entry {first + 1} ({prior.SourceName} -> {prior.DestinationName}, beside {prior.File}) and " +
                        $"entry {i + 1} ({sourceName} -> {destinationName}, beside {file}).");
                }
                destinations[key] = i;
                copyTargets.Add((component, dirId));
            }

            if (CopyFiles.Any())
                AddCopyFiles(doc, package, copyTargets);

            foreach (var assoc in FileAssociations)
            {
                var component = FindFile(doc, assoc.FileId)?.Parent;
                if (component == null) continue;

                // Non-advertised: WiX writes these as Registry rows on the file's
                // component.  Icon is the Id of an installed file with an icon resource.
                var extension = new XElement(Wix + "Extension",
                    new XAttribute("Id", assoc.Extension));
                if (!string.IsNullOrEmpty(assoc.ContentType))
                    extension.Add(new XAttribute("ContentType", assoc.ContentType));
                foreach (var verb in assoc.Verbs)
                {
                    var v = new XElement(Wix + "Verb",
                        new XAttribute("Id", verb.Id),
                        new XAttribute("TargetFile", assoc.FileId),
                        new XAttribute("Argument", verb.Args));
                    if (!string.IsNullOrEmpty(verb.Label))
                        v.Add(new XAttribute("Command", verb.Label));
                    extension.Add(v);
                }

                var progId = new XElement(Wix + "ProgId",
                    new XAttribute("Id", assoc.ProgId),
                    new XAttribute("Icon", assoc.IconFileId),
                    new XAttribute("IconIndex", assoc.IconIndex));
                if (!string.IsNullOrEmpty(assoc.Description))
                    progId.Add(new XAttribute("Description", assoc.Description));
                progId.Add(extension);
                component.Add(progId);
            }
        }

        /// <summary>
        /// Each copy gets its own component (apCopyN) beside the anchor file's component: the CopyFile,
        /// a RemoveFile on uninstall, and a registry key path.  That component being installed is the
        /// record that this product made the copy, so uninstall deletes only a copy this product (or
        /// an earlier version of it) created.  It is in a hidden feature of its own that nothing
        /// selects but the apCopyCheck script (CopyFilesCheck.js), which runs when the folders and the
        /// other features' states are final.  See issues #60 and #62 and the notes in the script.
        /// </summary>
        void AddCopyFiles(XDocument doc, XElement package, List<(XElement Component, string DirId)> copyTargets)
        {
            string upgradeCode = ((string?)package.Attribute("UpgradeCode") ?? string.Empty).Trim('{', '}').ToUpperInvariant();
            string key = upgradeCode.Length > 0
                ? $"Software\\AlliePack\\CopyFiles\\{upgradeCode}"
                : "Software\\AlliePack\\CopyFiles\\[ProductCode]";
            var entries = new List<string>();

            for (int i = 0; i < CopyFiles.Count; i++)
            {
                var (_, sourceName, destinationName, _) = CopyFiles[i];
                var (anchor, dirId) = copyTargets[i];
                string anchorId = (string?)anchor.Attribute("Id")
                    ?? throw new System.InvalidOperationException(
                        $"copyFiles '{destinationName}': the component that installs the anchor file has no Id.");
                string id = "apCopy" + (i + 1);

                var component = new XElement(Wix + "Component",
                    new XAttribute("Id", id),
                    new XAttribute("Guid", StableGuid($"{upgradeCode}|copyFiles|{dirId}|{destinationName.ToUpperInvariant()}")),
                    new XElement(Wix + "RegistryValue",
                        new XAttribute("Root", "HKMU"),
                        new XAttribute("Key", key),
                        new XAttribute("Name", $"{dirId}\\{FormattedLiteral(destinationName)}"),
                        new XAttribute("Type", "string"),
                        new XAttribute("Value", $"[{dirId}]{FormattedLiteral(destinationName)}"),
                        new XAttribute("KeyPath", "yes")),
                    // SourceDirectory + SourceName copies an existing file (MoveFile table, copy option).
                    new XElement(Wix + "CopyFile",
                        new XAttribute("Id", id),
                        new XAttribute("SourceDirectory", dirId),
                        new XAttribute("SourceName", sourceName),
                        new XAttribute("DestinationDirectory", dirId),
                        new XAttribute("DestinationName", destinationName)),
                    // MoveFile copies are not tracked as installed files, so remove the copy explicitly.
                    new XElement(Wix + "RemoveFile",
                        new XAttribute("Id", "apCopyRemove" + (i + 1)),
                        new XAttribute("Directory", dirId),
                        new XAttribute("Name", destinationName),
                        new XAttribute("On", "uninstall")));

                // Same directory as the anchor: a sibling inherits it from the enclosing Directory;
                // an anchor that names its Directory directly passes it on.
                if (anchor.Attribute("Directory") is XAttribute direct)
                    component.Add(new XAttribute("Directory", direct.Value));
                anchor.AddAfterSelf(component);

                // Level above any INSTALLLEVEL in use: only the check selects it.
                package.Add(new XElement(Wix + "Feature",
                    new XAttribute("Id", id),
                    new XAttribute("Title", id),
                    new XAttribute("Level", "32767"),
                    new XAttribute("Display", "hidden"),
                    new XAttribute("AllowAdvertise", "no"),
                    new XElement(Wix + "ComponentRef", new XAttribute("Id", id))));

                entries.Add($"apCheckCopy({JsString(id)}, {JsString(anchorId)}, {JsString(dirId)}, {JsString(sourceName)}, {JsString(destinationName)});");
            }

            package.Add(new XElement(Wix + "CustomAction",
                new XAttribute("Id", "apCopyCheck"),
                new XAttribute("Script", "jscript"),
                new XCData(CopyFilesCheckScript(entries))));
            // After CostFinalize: directory properties hold the final paths, and feature states may
            // still be changed.  After MigrateFeatureStates too, which would otherwise overrule the
            // check in an upgrade.  Execute sequence only, so a silent install runs it too.
            GetOrAdd(package, "InstallExecuteSequence").Add(new XElement(Wix + "Custom",
                new XAttribute("Action", "apCopyCheck"),
                new XAttribute("After", "MigrateFeatureStates"),
                new XAttribute("Condition", "NOT REMOVE~=\"ALL\"")));
        }

        /// <summary>
        /// WiX takes a script custom action's text only from a file (ScriptSourceFile), not from the
        /// element.  Writes each inline script to <paramref name="directory"/> and points its action
        /// there.  Runs last, when nothing changes the script any more: Id shortening edits it.
        /// </summary>
        /// <param name="relative">Write the bare file name, for a source compiled from that directory.</param>
        internal static void MoveScriptsToFiles(XDocument doc, string directory, bool relative)
        {
            foreach (var action in doc.Descendants(Wix + "CustomAction")
                .Where(a => a.Attribute("Script") != null && a.Attribute("ScriptSourceFile") == null).ToList())
            {
                string name = (string?)action.Attribute("Id")
                    + ((string?)action.Attribute("Script") == "vbscript" ? ".vbs" : ".js");
                string path = System.IO.Path.Combine(directory, name);
                System.IO.Directory.CreateDirectory(directory);
                System.IO.File.WriteAllText(path, action.Value);
                action.RemoveNodes();
                action.SetAttributeValue("ScriptSourceFile", relative ? name : path);
            }
        }

        internal static string CopyFilesCheckScript(IEnumerable<string> entries)
        {
            using var stream = typeof(InstallerExtras).Assembly.GetManifestResourceStream("AlliePack.CopyFilesCheck.js")
                ?? throw new System.InvalidOperationException("Embedded resource CopyFilesCheck.js is missing.");
            using var reader = new System.IO.StreamReader(stream);
            string script = reader.ReadToEnd();
            const string marker = "/*COPIES*/";
            if (!script.Contains(marker))
                throw new System.InvalidOperationException("CopyFilesCheck.js has no /*COPIES*/ marker.");
            return script.Replace(marker, string.Join("\n", entries));
        }

        // Registry Name and Value are Formatted columns: a bracket in a file name is escaped.
        static string FormattedLiteral(string value) =>
            value.Replace("[", "\u0001").Replace("]", "[\\]]").Replace("\u0001", "[\\[]");

        static string JsString(string value)
        {
            var sb = new System.Text.StringBuilder("\"");
            foreach (char c in value)
            {
                if (c == '\\' || c == '"') sb.Append('\\').Append(c);
                // Brackets too: the script must hold none (see CopyFilesCheck.js).
                else if (c < 0x20 || c > 0x7e || c == '[' || c == ']') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>Name-based GUID (SHA-1, version 5 layout), so a component keeps its GUID
        /// across builds and versions.</summary>
        internal static string StableGuid(string name)
        {
            byte[] hash;
            using (var sha = System.Security.Cryptography.SHA1.Create())
                hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(name));
            var b = new byte[16];
            System.Array.Copy(hash, b, 16);
            b[6] = (byte)((b[6] & 0x0F) | 0x50);
            b[8] = (byte)((b[8] & 0x3F) | 0x80);
            string hex = string.Concat(b.Select(x => x.ToString("X2")));
            return $"{{{hex.Substring(0, 8)}-{hex.Substring(8, 4)}-{hex.Substring(12, 4)}-{hex.Substring(16, 4)}-{hex.Substring(20)}}}";
        }

        /// <summary>
        /// AppSearch property plus LaunchCondition.  With Type="directory" the search sets the
        /// property only when the directory the value names exists; a nested FileSearch narrows
        /// that to the file existing in it.  "Installed OR" keeps the check off uninstall,
        /// repair and modify, so a product whose prerequisite was removed can still be removed.
        /// </summary>
        internal static void AddRequirement(XElement package, RequirementConfig req, int index)
        {
            string property = "APREQUIRES" + index;
            var reg = new XElement(Wix + "RegistrySearch",
                new XAttribute("Id", "apRequires" + index + "Reg"),
                new XAttribute("Root", req.Registry.Root.ToUpperInvariant()),
                new XAttribute("Key", req.Registry.Key),
                new XAttribute("Type", "directory"));
            if (!string.IsNullOrEmpty(req.Registry.Value))
                reg.Add(new XAttribute("Name", req.Registry.Value));
            if (req.Registry.Bitness is int bits)
                reg.Add(new XAttribute("Bitness", bits == 32 ? "always32" : "always64"));
            if (!string.IsNullOrEmpty(req.File))
                reg.Add(new XElement(Wix + "FileSearch",
                    new XAttribute("Id", "apRequires" + index + "File"),
                    new XAttribute("Name", req.File)));

            package.Add(new XElement(Wix + "Property",
                new XAttribute("Id", property),
                new XAttribute("Secure", "yes"),
                reg));

            package.Add(new XElement(Wix + "Launch",
                new XAttribute("Condition", $"Installed OR {property}"),
                new XAttribute("Message", RequirementMessage(req))));
        }

        internal static string RequirementMessage(RequirementConfig req) =>
            !string.IsNullOrWhiteSpace(req.Message)
                ? req.Message!
                : $"{req.Name} must be installed first. Install {req.Name}, then run this setup again.";

        /// <summary>
        /// onlyIf: a file search, and level 0 for the feature when it finds nothing.  Level 0 hides
        /// the feature and keeps it from being installed, also in a silent install.  "NOT Installed"
        /// limits that to a first install: in maintenance a level 0 feature would be left behind,
        /// so one whose file has since gone must still be removable.
        /// </summary>
        internal static void AddOnlyIf(XDocument doc, XElement package, string featureId, string file, int index)
        {
            var feature = doc.Descendants(Wix + "Feature").FirstOrDefault(f => (string?)f.Attribute("Id") == featureId)
                ?? throw new System.InvalidOperationException($"onlyIf '{file}': cannot find feature '{featureId}'.");
            string property = "APONLYIF" + index;
            var (directory, name) = SplitSearchPath(file);
            package.Add(new XElement(Wix + "Property",
                new XAttribute("Id", property),
                new XAttribute("Secure", "yes"),
                new XElement(Wix + "DirectorySearch",
                    new XAttribute("Id", "apOnlyIf" + index + "Dir"),
                    new XAttribute("Path", directory),
                    new XAttribute("Depth", "0"),
                    new XElement(Wix + "FileSearch",
                        new XAttribute("Id", "apOnlyIf" + index + "File"),
                        new XAttribute("Name", name)))));
            feature.Add(new XElement(Wix + "Level",
                new XAttribute("Value", "0"),
                new XAttribute("Condition", $"NOT Installed AND NOT {property}")));
        }

        /// <summary>Directory and file name of a search path.  A folder property already ends with a
        /// backslash, so "[AppDataFolder]\Vendor" becomes "[AppDataFolder]Vendor".</summary>
        internal static (string Directory, string Name) SplitSearchPath(string path)
        {
            string p = path.Replace('/', '\\');
            int cut = p.LastIndexOf('\\');
            int close = p.StartsWith("[") ? p.IndexOf(']') : -1;
            string directory = cut > close ? p.Substring(0, cut) : p.Substring(0, close + 1);
            string name = p.Substring(cut > close ? cut + 1 : close + 1);
            if (close > 0 && directory.Length > close + 1 && directory[close + 1] == '\\')
                directory = directory.Remove(close + 1, 1);
            return (directory, name);
        }

        /// <summary>Stands for "when: removed" until the file's component is known.</summary>
        internal const string WhenRemoved = "<when removed>";

        internal static string CustomActionCondition(string? condition, string? componentId)
        {
            if (condition == null) return DefaultCustomActionCondition(componentId);
            if (condition != WhenRemoved) return condition;
            // Installed now, absent when the transaction ends: uninstall, the removal half of an
            // upgrade, and a modify that deselects the file's feature.
            return string.IsNullOrEmpty(componentId) ? "REMOVE~=\"ALL\"" : $"?{componentId}=3 AND ${componentId}=2";
        }

        /// <summary>Default customActions condition: the file's component is installed locally when
        /// this transaction ends, i.e. it is being installed now (install, repair) or is already
        /// installed and left alone (a modify that changes another feature).  False on uninstall and
        /// when the file's optional feature is not selected, so the action never runs a program that
        /// is not there.  Without a component Id, falls back to NOT REMOVE~="ALL".</summary>
        internal static string DefaultCustomActionCondition(string? componentId) =>
            string.IsNullOrEmpty(componentId)
                ? "NOT REMOVE~=\"ALL\""
                : $"${componentId}=3 OR (?{componentId}=3 AND ${componentId}<>2)";

        /// <summary>Directory Id a component installs into: its Directory attribute, or the nearest
        /// enclosing Directory, DirectoryRef or StandardDirectory.</summary>
        static string? DirectoryIdOf(XElement component)
        {
            if (component.Attribute("Directory") is XAttribute direct) return direct.Value;
            var dir = component.Ancestors().FirstOrDefault(a =>
                a.Name == Wix + "Directory" || a.Name == Wix + "DirectoryRef" || a.Name == Wix + "StandardDirectory");
            return (string?)dir?.Attribute("Id");
        }

        static XElement? FindFile(XDocument doc, string fileId) =>
            doc.Descendants(Wix + "File").FirstOrDefault(f => (string?)f.Attribute("Id") == fileId);

        static XElement ExeAction(string id, string fileId, string? args)
        {
            // WiX requires ExeCommand with FileRef; an empty value means "no arguments".
            return new XElement(Wix + "CustomAction",
                new XAttribute("Id", id),
                new XAttribute("FileRef", fileId),
                new XAttribute("ExeCommand", args ?? string.Empty),
                new XAttribute("Return", "asyncNoWait"));
        }

        static void AddWixVariable(XElement package, string id, string value)
        {
            package.Elements(Wix + "WixVariable")
                .Where(v => (string?)v.Attribute("Id") == id)
                .Remove();
            package.Add(new XElement(Wix + "WixVariable",
                new XAttribute("Id", id),
                new XAttribute("Value", value)));
        }

        static XElement GetOrAdd(XElement package, string name)
        {
            var el = package.Elements(Wix + name).FirstOrDefault();
            if (el == null)
            {
                el = new XElement(Wix + name);
                package.Add(el);
            }
            return el;
        }
    }

    /// <summary>A file association with its files already pinned to File Ids.</summary>
    internal class FileAssociation
    {
        public string Extension { get; set; } = string.Empty;
        public string ProgId { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string FileId { get; set; } = string.Empty;
        public string IconFileId { get; set; } = string.Empty;
        public int IconIndex { get; set; }
        public string? ContentType { get; set; }
        public List<FileAssociationVerbConfig> Verbs { get; set; } = new();
    }
}
