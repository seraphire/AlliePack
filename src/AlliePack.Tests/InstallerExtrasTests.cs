using System.Linq;
using System.Xml.Linq;
using Xunit;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using AlliePack;

namespace AlliePack.Tests
{
    public class InstallerExtrasTests
    {
        static readonly XNamespace Wix  = "http://wixtoolset.org/schemas/v4/wxs";
        static readonly XNamespace Util = "http://wixtoolset.org/schemas/v4/wxs/util";

        private static AlliePackConfig Parse(string yaml)
        {
            var deserializer = new DeserializerBuilder()
                .WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithTypeConverter(new ConditionalStringConverter())
                .WithTypeConverter(new VersionSourceConverter())
                .WithTypeConverter(new UiConfigConverter())
                .Build();
            return deserializer.Deserialize<AlliePackConfig>(yaml);
        }

        private const string MinimalYaml =
            "product:\n  name: Test\n  upgradeCode: 00000000-0000-0000-0000-000000000001\n";

        private static XDocument NewDoc() => new XDocument(
            new XElement(Wix + "Wix",
                new XElement(Wix + "Package",
                    new XElement(Wix + "Component",
                        new XElement(Wix + "File", new XAttribute("Id", "apFile1"))))));

        // -----------------------------------------------------------------------
        // Parsing
        // -----------------------------------------------------------------------

        [Fact]
        public void Ui_Block_ParsesArtworkAndLaunchOnExit()
        {
            var config = Parse(MinimalYaml +
                "ui:\n" +
                "  type: standard\n" +
                "  banner: art/banner.bmp\n" +
                "  launchOnExit:\n" +
                "    file: \"[INSTALLDIR]\\\\App.exe\"\n" +
                "    text: Launch App\n" +
                "    checked: true\n" +
                "  dialog: art/dialog.bmp\n");

            Assert.Equal("art/banner.bmp", config.Ui.Banner);
            Assert.Equal("art/dialog.bmp", config.Ui.Dialog);
            Assert.NotNull(config.Ui.LaunchOnExit);
            Assert.Equal("[INSTALLDIR]\\App.exe", config.Ui.LaunchOnExit!.File);
            Assert.Equal("Launch App", config.Ui.LaunchOnExit.Text);
            Assert.True(config.Ui.LaunchOnExit.Checked);
        }

        [Fact]
        public void RunAfterInstall_DefaultCondition_SkipsUninstall()
        {
            var config = Parse(MinimalYaml +
                "runAfterInstall:\n  - file: \"[INSTALLDIR]\\\\App.exe\"\n    args: update\n");
            Assert.Single(config.RunAfterInstall);
            Assert.Equal("NOT REMOVE~=\"ALL\"", config.RunAfterInstall[0].Condition);
        }

        [Fact]
        public void XmlEdits_Parse()
        {
            var config = Parse(MinimalYaml +
                "xmlEdits:\n  - file: a.xml\n    path: /Root/@x\n    value: \"[INSTALLDIR]y\"\n");
            Assert.Single(config.XmlEdits);
            Assert.Equal("/Root/@x", config.XmlEdits[0].Path);
            Assert.Null(config.XmlEdits[0].Name);
        }

        [Fact]
        public void Environment_Part_DefaultsToAll()
        {
            var config = Parse(MinimalYaml + "environment:\n  - name: PATH\n    value: x\n");
            Assert.Equal("all", config.Environment[0].Part);
        }

        [Fact]
        public void Product_IconAndMajorUpgrade_Parse()
        {
            var config = Parse(MinimalYaml + "  icon: app.ico\n  majorUpgrade: true\n");
            Assert.Equal("app.ico", config.Product.Icon);
            Assert.True(config.Product.MajorUpgrade);
        }

        // -----------------------------------------------------------------------
        // WXS output
        // -----------------------------------------------------------------------

        [Fact]
        public void LaunchOnExit_AddsCheckboxActionAndFinishPublish()
        {
            var doc = NewDoc();
            var extras = new InstallerExtras { LaunchOnExit = ("apFile1", "Launch it", null, false) };
            extras.Apply(doc);

            var props = doc.Descendants(Wix + "Property").ToDictionary(p => (string)p.Attribute("Id")!, p => (string)p.Attribute("Value")!);
            Assert.Equal("Launch it", props["WIXUI_EXITDIALOGOPTIONALCHECKBOXTEXT"]);
            Assert.False(props.ContainsKey("WIXUI_EXITDIALOGOPTIONALCHECKBOX"));

            var ca = doc.Descendants(Wix + "CustomAction").Single();
            Assert.Equal("apFile1", (string?)ca.Attribute("FileRef"));
            Assert.Equal("", (string?)ca.Attribute("ExeCommand"));   // WiX requires the attribute

            var publish = doc.Descendants(Wix + "Publish").Single();
            Assert.Equal("ExitDialog", (string?)publish.Attribute("Dialog"));
            Assert.Equal("apLaunchOnExit", (string?)publish.Attribute("Value"));
        }

        [Fact]
        public void RunAfterInstall_ChainsAfterInstallFinalize()
        {
            var doc = NewDoc();
            var extras = new InstallerExtras();
            extras.RunAfterInstall.Add(("apFile1", "a", "c1"));
            extras.RunAfterInstall.Add(("apFile1", "b", "c2"));
            extras.Apply(doc);

            var customs = doc.Descendants(Wix + "Custom").ToList();
            Assert.Equal("InstallFinalize", (string?)customs[0].Attribute("After"));
            Assert.Equal("apRunAfterInstall1", (string?)customs[1].Attribute("After"));
            Assert.Equal("c2", (string?)customs[1].Attribute("Condition"));
        }

        [Fact]
        public void XmlEdit_LandsInTheFilesComponent()
        {
            var doc = NewDoc();
            var extras = new InstallerExtras();
            extras.XmlEdits.Add(("apFile1", "/Root/@x", null, "[INSTALLDIR]y"));
            extras.Apply(doc);

            var xml = doc.Descendants(Util + "XmlFile").Single();
            Assert.Equal("Component", xml.Parent!.Name.LocalName);
            Assert.Equal("[#apFile1]", (string?)xml.Attribute("File"));
            Assert.Equal("setValue", (string?)xml.Attribute("Action"));
            Assert.Null(xml.Attribute("Name"));
        }

        // Two installed files, each in its own component, under the given directory Ids, with
        // both components in feature Main (and the first also in feature Extra).
        private static XDocument TwoFileDoc(string dir1, string dir2) => new XDocument(
            new XElement(Wix + "Wix",
                new XElement(Wix + "Package",
                    new XAttribute("UpgradeCode", "{00000000-0000-0000-0000-000000000001}"),
                    new XElement(Wix + "Directory", new XAttribute("Id", dir1),
                        new XElement(Wix + "Component", new XAttribute("Id", "Component.A"),
                            new XElement(Wix + "File", new XAttribute("Id", "apFile1")))),
                    dir1 == dir2
                        ? null
                        : new XElement(Wix + "Directory", new XAttribute("Id", dir2)),
                    new XElement(Wix + "DirectoryRef", new XAttribute("Id", dir2),
                        new XElement(Wix + "Component", new XAttribute("Id", "Component.B"),
                            new XElement(Wix + "File", new XAttribute("Id", "apFile2")))),
                    new XElement(Wix + "Feature", new XAttribute("Id", "Main"),
                        new XElement(Wix + "ComponentRef", new XAttribute("Id", "Component.A")),
                        new XElement(Wix + "ComponentRef", new XAttribute("Id", "Component.B"))),
                    new XElement(Wix + "Feature", new XAttribute("Id", "Extra"),
                        new XElement(Wix + "ComponentRef", new XAttribute("Id", "Component.A"))))));

        static XElement ComponentById(XDocument doc, string id) =>
            doc.Descendants(Wix + "Component").Single(c => (string?)c.Attribute("Id") == id);

        static string[] FeaturesOf(XDocument doc, string componentId) =>
            doc.Descendants(Wix + "ComponentRef")
                .Where(r => (string?)r.Attribute("Id") == componentId)
                .Select(r => (string)r.Parent!.Attribute("Id")!)
                .ToArray();

        [Fact]
        public void CopyFiles_SameDestinationInOneDirectory_FromDifferentAnchors_Throws()
        {
            var doc = TwoFileDoc("INSTALLDIR", "INSTALLDIR");
            var extras = new InstallerExtras();
            extras.CopyFiles.Add(("apFile1", "VB6.EXE", "gmVB6.exe", "[INSTALLDIR]\\A.exe"));
            extras.CopyFiles.Add(("apFile2", "OTHER.EXE", "GMVB6.EXE", "[INSTALLDIR]\\B.exe"));

            var ex = Assert.Throws<System.InvalidOperationException>(() => extras.Apply(doc));
            Assert.Contains("INSTALLDIR", ex.Message);
            Assert.Contains("entry 1 (VB6.EXE -> gmVB6.exe, beside [INSTALLDIR]\\A.exe)", ex.Message);
            Assert.Contains("entry 2 (OTHER.EXE -> GMVB6.EXE, beside [INSTALLDIR]\\B.exe)", ex.Message);
            Assert.Empty(doc.Descendants(Wix + "CopyFile"));
        }

        [Fact]
        public void CopyFiles_SameDestinationInDifferentDirectories_EmitsOneComponentEach()
        {
            var doc = TwoFileDoc("INSTALLDIR", "BINDIR");
            var extras = new InstallerExtras();
            extras.CopyFiles.Add(("apFile1", "VB6.EXE", "gmVB6.exe", "[INSTALLDIR]\\A.exe"));
            extras.CopyFiles.Add(("apFile2", "VB6.EXE", "gmVB6.exe", "[INSTALLDIR]\\bin\\B.exe"));
            extras.Apply(doc);

            var copies = doc.Descendants(Wix + "CopyFile").ToList();
            Assert.Equal(2, copies.Count);
            Assert.Equal("INSTALLDIR", (string?)copies[0].Attribute("DestinationDirectory"));
            Assert.Equal("BINDIR",     (string?)copies[1].Attribute("DestinationDirectory"));
            Assert.Equal("apCopy1", (string?)copies[0].Parent!.Attribute("Id"));
            Assert.Equal("apCopy2", (string?)copies[1].Parent!.Attribute("Id"));

            var removes = doc.Descendants(Wix + "RemoveFile").ToList();
            Assert.Equal(2, removes.Count);
            Assert.Equal("INSTALLDIR", (string?)removes[0].Attribute("Directory"));
            Assert.Equal("BINDIR",     (string?)removes[1].Attribute("Directory"));

            // Same name in two folders: two different components, two different GUIDs.
            Assert.NotEqual((string?)ComponentById(doc, "apCopy1").Attribute("Guid"),
                            (string?)ComponentById(doc, "apCopy2").Attribute("Guid"));
        }

        [Fact]
        public void CopyFiles_CopyAndRemovalLiveInOwnComponent_NotTheAnchors()
        {
            var doc = TwoFileDoc("INSTALLDIR", "BINDIR");
            var extras = new InstallerExtras();
            extras.CopyFiles.Add(("apFile1", "VB6.EXE", "VB6Ex-Host.exe", "[INSTALLDIR]\\A.exe"));
            extras.Apply(doc);

            // The anchor keeps only its file: removing the copy must not follow the anchor.
            var anchor = ComponentById(doc, "Component.A");
            Assert.Empty(anchor.Elements(Wix + "CopyFile"));
            Assert.Empty(anchor.Elements(Wix + "RemoveFile"));

            // The owner component is a sibling (same directory) carrying copy, removal and key path.
            var owner = ComponentById(doc, "apCopy1");
            Assert.Same(anchor.Parent, owner.Parent);
            Assert.Equal("VB6.EXE", (string?)owner.Element(Wix + "CopyFile")!.Attribute("SourceName"));
            Assert.Equal("VB6Ex-Host.exe", (string?)owner.Element(Wix + "CopyFile")!.Attribute("DestinationName"));
            var remove = owner.Element(Wix + "RemoveFile")!;
            Assert.Equal("VB6Ex-Host.exe", (string?)remove.Attribute("Name"));
            Assert.Equal("uninstall", (string?)remove.Attribute("On"));

            var reg = owner.Element(Wix + "RegistryValue")!;
            Assert.Equal("HKMU", (string?)reg.Attribute("Root"));
            Assert.Equal("yes", (string?)reg.Attribute("KeyPath"));
            Assert.Equal("Software\\AlliePack\\CopyFiles\\00000000-0000-0000-0000-000000000001", (string?)reg.Attribute("Key"));
            Assert.Equal("INSTALLDIR\\VB6Ex-Host.exe", (string?)reg.Attribute("Name"));
            Assert.Equal("[INSTALLDIR]VB6Ex-Host.exe", (string?)reg.Attribute("Value"));

            // A hidden feature of its own that only the check selects.  In the anchor's feature, a
            // copy that is not made would keep the anchor file from being uninstalled (#62).
            Assert.Equal(new[] { "apCopy1" }, FeaturesOf(doc, "apCopy1"));
            var feature = doc.Descendants(Wix + "Feature").Single(f => (string?)f.Attribute("Id") == "apCopy1");
            Assert.Equal("32767", (string?)feature.Attribute("Level"));
            Assert.Equal("hidden", (string?)feature.Attribute("Display"));
        }

        [Fact]
        public void CopyFiles_OwnerComponentGuid_IsStableAcrossBuilds()
        {
            string Build()
            {
                var doc = TwoFileDoc("INSTALLDIR", "BINDIR");
                var extras = new InstallerExtras();
                extras.CopyFiles.Add(("apFile1", "VB6.EXE", "VB6Ex-Host.exe", "[INSTALLDIR]\\A.exe"));
                extras.Apply(doc);
                return (string)ComponentById(doc, "apCopy1").Attribute("Guid")!;
            }
            string guid = Build();
            Assert.Equal(guid, Build());
            Assert.Matches("^\\{[0-9A-F]{8}-[0-9A-F]{4}-5[0-9A-F]{3}-[89AB][0-9A-F]{3}-[0-9A-F]{12}\\}$", guid);
        }

        [Fact]
        public void CopyFiles_SchedulesOwnershipCheckWhenStatesAreFinal()
        {
            var doc = TwoFileDoc("INSTALLDIR", "BINDIR");
            var extras = new InstallerExtras();
            extras.CopyFiles.Add(("apFile1", "VB6.EXE", "VB6Ex-Host.exe", "[INSTALLDIR]\\A.exe"));
            extras.CopyFiles.Add(("apFile2", "a\"b[1].exe", "c.exe", "[INSTALLDIR]\\bin\\B.exe"));
            extras.Apply(doc);

            var ca = doc.Descendants(Wix + "CustomAction").Single(c => (string?)c.Attribute("Id") == "apCopyCheck");
            Assert.Equal("jscript", (string?)ca.Attribute("Script"));
            string script = ca.Value;
            Assert.Contains("apCheckCopy(\"apCopy1\", \"Component.A\", \"INSTALLDIR\", \"VB6.EXE\", \"VB6Ex-Host.exe\");", script);
            Assert.Contains("apCheckCopy(\"apCopy2\", \"Component.B\", \"BINDIR\", \"a\\\"b\\u005b1\\u005d.exe\", \"c.exe\");", script);
            Assert.DoesNotContain("/*COPIES*/", script);
            // Windows Installer could format bracketed names in the script text.
            Assert.DoesNotContain("[", script);
            Assert.DoesNotContain("]", script);

            var custom = doc.Descendants(Wix + "Custom").Single(c => (string?)c.Attribute("Action") == "apCopyCheck");
            Assert.Equal("InstallExecuteSequence", custom.Parent!.Name.LocalName);
            Assert.Equal("MigrateFeatureStates", (string?)custom.Attribute("After"));
            Assert.Equal("NOT REMOVE~=\"ALL\"", (string?)custom.Attribute("Condition"));
        }

        [Fact]
        public void CopyFiles_LongDirectoryId_ShortenedEverywhereItIsReferenced()
        {
            string longDir = "INSTALLDIR." + new string('x', 80);
            var doc = TwoFileDoc(longDir, "BINDIR");
            var extras = new InstallerExtras();
            extras.CopyFiles.Add(("apFile1", "VB6.EXE", "VB6Ex-Host.exe", "[INSTALLDIR]\\A.exe"));
            extras.Apply(doc);

            // --export-wxs shortens over-long Ids after the extras are applied.
            InstallerBuilder.ShortenLongIds(doc);

            string shortDir = (string)doc.Descendants(Wix + "Directory").First().Attribute("Id")!;
            Assert.NotEqual(longDir, shortDir);
            Assert.Equal(shortDir, (string?)doc.Descendants(Wix + "CopyFile").Single().Attribute("DestinationDirectory"));
            Assert.Equal($"[{shortDir}]VB6Ex-Host.exe",
                (string?)ComponentById(doc, "apCopy1").Element(Wix + "RegistryValue")!.Attribute("Value"));
            string script = doc.Descendants(Wix + "CustomAction").Single().Value;
            Assert.Contains($"apCheckCopy(\"apCopy1\", \"Component.A\", \"{shortDir}\", ", script);
            Assert.DoesNotContain(longDir, script);
            Assert.DoesNotContain("[", script);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void CopyFiles_ScriptIsMovedToAFile(bool relative)
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "alliepack-script-" + System.Guid.NewGuid().ToString("N"));
            try
            {
                var doc = TwoFileDoc("INSTALLDIR", "BINDIR");
                var extras = new InstallerExtras();
                extras.CopyFiles.Add(("apFile1", "VB6.EXE", "VB6Ex-Host.exe", "[INSTALLDIR]\\A.exe"));
                extras.Apply(doc);
                string script = doc.Descendants(Wix + "CustomAction").Single().Value;

                InstallerExtras.MoveScriptsToFiles(doc, dir, relative);

                var ca = doc.Descendants(Wix + "CustomAction").Single();
                string path = System.IO.Path.Combine(dir, "apCopyCheck.js");
                Assert.Equal(relative ? "apCopyCheck.js" : path, (string?)ca.Attribute("ScriptSourceFile"));
                Assert.Empty(ca.Nodes());   // WiX rejects text in the element
                Assert.Equal(script, System.IO.File.ReadAllText(path));
            }
            finally
            {
                if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void CopyFiles_None_AddsNoCheck()
        {
            var doc = TwoFileDoc("INSTALLDIR", "BINDIR");
            new InstallerExtras { BannerBmp = "b.bmp" }.Apply(doc);
            Assert.Empty(doc.Descendants(Wix + "CustomAction"));
        }

        [Fact]
        public void Artwork_AddsWixVariables()
        {
            var doc = NewDoc();
            new InstallerExtras { BannerBmp = @"C:\b.bmp", DialogBmp = @"C:\d.bmp" }.Apply(doc);

            var vars = doc.Descendants(Wix + "WixVariable").ToDictionary(v => (string)v.Attribute("Id")!, v => (string)v.Attribute("Value")!);
            Assert.Equal(@"C:\b.bmp", vars["WixUIBannerBmp"]);
            Assert.Equal(@"C:\d.bmp", vars["WixUIDialogBmp"]);
        }
        // -----------------------------------------------------------------------
        // customActions
        // -----------------------------------------------------------------------

        private static XDocument DocWithComponent(string componentId) => new XDocument(
            new XElement(Wix + "Wix",
                new XElement(Wix + "Package",
                    new XElement(Wix + "Component", new XAttribute("Id", componentId),
                        new XElement(Wix + "File", new XAttribute("Id", "apFile1"))))));

        [Fact]
        public void CustomActions_DefaultCondition_FollowsTheFilesComponent()
        {
            // An optional feature that is not selected must not run a program it did not install.
            var doc = DocWithComponent("Component.tool.exe_1");
            var extras = new InstallerExtras();
            extras.CustomActions.Add(("apFile1", "/setup", "InstallFiles", null, true, false));
            extras.Apply(doc);

            var custom = doc.Descendants(Wix + "Custom").Single();
            Assert.Equal("$Component.tool.exe_1=3 OR (?Component.tool.exe_1=3 AND $Component.tool.exe_1<>2)",
                (string?)custom.Attribute("Condition"));
            Assert.Equal("InstallFiles", (string?)custom.Attribute("After"));

            var ca = doc.Descendants(Wix + "CustomAction").Single();
            Assert.Equal("deferred", (string?)ca.Attribute("Execute"));
            Assert.Equal("no", (string?)ca.Attribute("Impersonate"));
            Assert.Equal("check", (string?)ca.Attribute("Return"));
        }

        [Fact]
        public void CustomActions_ExplicitCondition_IsKept()
        {
            var doc = DocWithComponent("Component.tool.exe_1");
            var extras = new InstallerExtras();
            extras.CustomActions.Add(("apFile1", "/remove", "InstallInitialize", "REMOVE~=\"ALL\"", false, true));
            extras.Apply(doc);

            Assert.Equal("REMOVE~=\"ALL\"", (string?)doc.Descendants(Wix + "Custom").Single().Attribute("Condition"));
            var ca = doc.Descendants(Wix + "CustomAction").Single();
            Assert.Equal("yes", (string?)ca.Attribute("Impersonate"));
            Assert.Equal("ignore", (string?)ca.Attribute("Return"));
        }

        [Fact]
        public void CustomActions_DefaultCondition_WithoutComponentId_SkipsUninstall()
        {
            var doc = NewDoc();
            var extras = new InstallerExtras();
            extras.CustomActions.Add(("apFile1", null, "InstallFiles", null, true, false));
            extras.Apply(doc);

            Assert.Equal("NOT REMOVE~=\"ALL\"", (string?)doc.Descendants(Wix + "Custom").Single().Attribute("Condition"));
        }
    }
}
