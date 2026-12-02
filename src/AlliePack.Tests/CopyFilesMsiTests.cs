using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using MsiInspector;
using WixSharp;
using Xunit;
using AlliePack;

namespace AlliePack.Tests
{
    /// <summary>
    /// copyFiles compiled into a real MSI (issue #60): the copy and its removal live in their own
    /// component, in the anchor's feature, and the JScript ownership check is sequenced after
    /// CostFinalize.  Install-time behaviour (fresh, foreign file, repair, major upgrade) still
    /// needs a Windows machine; test/copyfiles-check covers the check's decisions.
    /// </summary>
    public class CopyFilesMsiTests : IDisposable
    {
        private readonly string _dir;

        public CopyFilesMsiTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "alliepack-copy-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { }
        }

        private string BuildMsi()
        {
            string exe = Path.Combine(_dir, "App.exe");
            System.IO.File.WriteAllText(exe, "exe");

            var root = new Dir("%ProgramFiles%",
                new Dir("CopyApp", new WixSharp.File(exe) { Id = "apFile1" }));

            var project = new Project("CopyApp", root)
            {
                GUID = new Guid("8d6c1f0e-5a3b-4c2d-9e7f-60a1b2c3d4e5"),
                OutDir = _dir,
                OutFileName = "CopyApp",
                UI = WUI.WixUI_ProgressOnly,
                MajorUpgrade = new MajorUpgrade
                {
                    Schedule = UpgradeSchedule.afterInstallInitialize,
                    DowngradeErrorMessage = "A newer version is installed.",
                },
            };

            var extras = new InstallerExtras();
            extras.CopyFiles.Add(("apFile1", "VB6.EXE", "VB6Ex-Host.exe", "[INSTALLDIR]\\App.exe"));
            project.WixSourceGenerated += extras.Apply;

            // Drop the dialog set so the compile does not depend on WixToolset.UI.wixext.
            project.WixSourceGenerated += doc =>
            {
                XNamespace ui = "http://wixtoolset.org/schemas/v4/wxs/ui";
                doc.Descendants(ui + "WixUI").Remove();
                doc.Descendants().Where(e => e.Name.LocalName == "UIRef").Remove();
            };

            Compiler.BuildWxs(project, Compiler.OutputType.MSI);

            string wxs = Path.Combine(_dir, "CopyApp.wxs");
            string msi = Path.Combine(_dir, "CopyApp.msi");

            // BuildWxs writes Source paths relative to the current directory, so wix must
            // run from there too.
            var psi = new ProcessStartInfo(WixTool.Path!)
            {
                Arguments = "build \"" + wxs + "\" -arch x86 -sw1044 -sw5437 -o \"" + msi + "\"",
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using (var p = Process.Start(psi)!)
            {
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.True(p.ExitCode == 0,
                    "wix build failed (" + p.ExitCode + "):" + Environment.NewLine + stdout + Environment.NewLine + stderr);
            }

            return msi;
        }

        [WixRequiredFact]
        public void Msi_CopyAndRemovalAreInTheirOwnComponent_InTheAnchorsFeature()
        {
            using var inspector = new Inspector(BuildMsi());
            string anchor = inspector.Files.Single(f => f.FileKey == "apFile1").ComponentKey;

            var move = inspector.Query("SELECT `Component_`, `SourceName`, `DestName`, `Options` FROM `MoveFile`").Single();
            Assert.Equal("apCopy1", (string)move["Component_"]!);
            Assert.Equal("VB6.EXE", (string)move["SourceName"]!);
            Assert.EndsWith("VB6Ex-Host.exe", (string)move["DestName"]!);
            Assert.Equal(0, Convert.ToInt32(move["Options"]));

            var remove = inspector.Query("SELECT `Component_`, `FileName`, `InstallMode` FROM `RemoveFile`")
                .Single(r => ((string)r["FileName"]!).EndsWith("VB6Ex-Host.exe"));
            Assert.Equal("apCopy1", (string)remove["Component_"]!);
            Assert.Equal(2, Convert.ToInt32(remove["InstallMode"]));

            // Registry key path, so the component's installed state is the ownership record.
            var component = inspector.Query("SELECT `ComponentId`, `KeyPath`, `Attributes` FROM `Component` WHERE `Component` = 'apCopy1'").Single();
            Assert.False(string.IsNullOrEmpty((string?)component["ComponentId"]));
            var reg = inspector.Query("SELECT `Registry`, `Root`, `Component_` FROM `Registry`")
                .Single(r => (string)r["Registry"]! == (string)component["KeyPath"]!);
            Assert.Equal(-1, Convert.ToInt32(reg["Root"]));   // HKMU
            Assert.Equal("apCopy1", (string)reg["Component_"]!);

            var features = inspector.Query("SELECT `Feature_`, `Component_` FROM `FeatureComponents`").ToList();
            var anchorFeatures = features.Where(f => (string)f["Component_"]! == anchor).Select(f => (string)f["Feature_"]!).ToList();
            var copyFeatures   = features.Where(f => (string)f["Component_"]! == "apCopy1").Select(f => (string)f["Feature_"]!).ToList();
            Assert.NotEmpty(copyFeatures);
            Assert.Equal(anchorFeatures.OrderBy(x => x), copyFeatures.OrderBy(x => x));
        }

        [WixRequiredFact]
        public void Msi_OwnershipCheck_IsInlineJScript_AfterCostFinalize()
        {
            using var inspector = new Inspector(BuildMsi());

            var ca = inspector.Query("SELECT `Action`, `Type`, `Target` FROM `CustomAction` WHERE `Action` = 'apCopyCheck'").Single();
            // 37 = JScript (5) + script text stored in Target (32); immediate, return checked.
            Assert.Equal(37, Convert.ToInt32(ca["Type"]));
            Assert.Contains("apCheckCopy(\"apCopy1\", ", (string)ca["Target"]!);
            Assert.Contains("\"VB6.EXE\", \"VB6Ex-Host.exe\");", (string)ca["Target"]!);

            var seq = inspector.Query("SELECT `Action`, `Sequence`, `Condition` FROM `InstallExecuteSequence`")
                .ToDictionary(r => (string)r["Action"]!);
            int check = Convert.ToInt32(seq["apCopyCheck"]["Sequence"]);
            Assert.True(check > Convert.ToInt32(seq["CostFinalize"]["Sequence"]));
            Assert.True(check < Convert.ToInt32(seq["InstallInitialize"]["Sequence"]));
            Assert.True(check < Convert.ToInt32(seq["MoveFiles"]["Sequence"]));
            Assert.Equal("NOT REMOVE~=\"ALL\"", (string?)seq["apCopyCheck"]["Condition"]);
        }
    }
}
