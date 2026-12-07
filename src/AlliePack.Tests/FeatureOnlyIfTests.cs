using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Xunit;
using AlliePack;

namespace AlliePack.Tests
{
    /// <summary>features[].onlyIf, and customActions when: removed.</summary>
    public class FeatureOnlyIfTests
    {
        static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";

        private static XDocument Doc() => new XDocument(new XElement(Wix + "Wix", new XElement(Wix + "Package",
            new XElement(Wix + "Component", new XAttribute("Id", "Comp1"), new XElement(Wix + "File", new XAttribute("Id", "apFile1"))),
            new XElement(Wix + "Feature", new XAttribute("Id", "F1")),
            new XElement(Wix + "Feature", new XAttribute("Id", "F2")))));

        private static FeatureConfig Feature(string file) =>
            new FeatureConfig { Id = "x", Name = "x", OnlyIf = new FeatureOnlyIfConfig { File = file } };

        [Fact]
        public void OnlyIf_SearchesForTheFile_AndDisablesOnlyThatFeatureOnFirstInstall()
        {
            var doc = Doc();
            var extras = new InstallerExtras();
            extras.OptionalFeatures.Add((() => "F2", @"[AppDataFolder]\Vendor\Product.cfg"));
            Assert.True(extras.HasAny);
            extras.Apply(doc);

            var prop = doc.Descendants(Wix + "Property").Single();
            Assert.Equal("APONLYIF1", (string?)prop.Attribute("Id"));
            var dir = prop.Element(Wix + "DirectorySearch")!;
            Assert.Equal("[AppDataFolder]Vendor", (string?)dir.Attribute("Path"));
            Assert.Equal("0", (string?)dir.Attribute("Depth"));
            Assert.Equal("Product.cfg", (string?)dir.Element(Wix + "FileSearch")!.Attribute("Name"));

            var level = doc.Descendants(Wix + "Level").Single();
            Assert.Equal("F2", (string?)level.Parent!.Attribute("Id"));
            Assert.Equal("0", (string?)level.Attribute("Value"));
            Assert.Equal("NOT Installed AND NOT APONLYIF1", (string?)level.Attribute("Condition"));
        }

        [Fact]
        public void OnlyIf_UnknownFeature_Throws()
        {
            var extras = new InstallerExtras();
            extras.OptionalFeatures.Add((() => "nope", @"C:\a\b.txt"));
            Assert.Throws<InvalidOperationException>(() => extras.Apply(Doc()));
        }

        [Theory]
        [InlineData(@"[AppDataFolder]\Vendor\Product.cfg", "[AppDataFolder]Vendor", "Product.cfg")]
        [InlineData(@"[AppDataFolder]Vendor/Product.cfg", "[AppDataFolder]Vendor", "Product.cfg")]
        [InlineData(@"[AppDataFolder]\Product.cfg", "[AppDataFolder]", "Product.cfg")]
        [InlineData(@"[AppDataFolder]Product.cfg", "[AppDataFolder]", "Product.cfg")]
        [InlineData(@"C:\a\b.txt", @"C:\a", "b.txt")]
        public void SplitSearchPath_Splits(string path, string directory, string name) =>
            Assert.Equal((directory, name), InstallerExtras.SplitSearchPath(path));

        [Theory]
        [InlineData("")]
        [InlineData("Product.cfg")]
        [InlineData(@"Vendor\Product.cfg")]
        [InlineData(@"[AppDataFolder]\Vendor\")]
        [InlineData(@"[AppDataFolder]\Vendor\*.cfg")]
        [InlineData(@"[INSTALLDIR]\app.exe")]
        public void OnlyIf_BadPath_Throws(string file) =>
            Assert.Throws<InvalidOperationException>(() =>
                InstallerBuilder.ValidateOnlyIf(new List<FeatureConfig> { Feature(file) }, customUi: false));

        [Fact]
        public void OnlyIf_CustomUi_Throws() =>
            Assert.Throws<InvalidOperationException>(() =>
                InstallerBuilder.ValidateOnlyIf(new List<FeatureConfig> { Feature(@"C:\a\b.txt") }, customUi: true));

        [Fact]
        public void WhenRemoved_FollowsTheFilesComponent()
        {
            var doc = Doc();
            var extras = new InstallerExtras();
            extras.CustomActions.Add(("apFile1", "/undo", "InstallInitialize", InstallerExtras.WhenRemoved, false, true));
            extras.Apply(doc);
            Assert.Equal("?Comp1=3 AND $Comp1=2", (string?)doc.Descendants(Wix + "Custom").Single().Attribute("Condition"));
        }

        [Theory]
        [InlineData("removed", "InstallInitialize", null, true)]
        [InlineData("removed", "InstallFiles", null, false)]
        [InlineData("removed", "InstallInitialize", "1", false)]
        [InlineData("later", "InstallInitialize", null, false)]
        public void When_IsValidated(string when, string after, string? condition, bool ok)
        {
            var actions = new List<CustomActionConfig>
            {
                new CustomActionConfig { File = @"[INSTALLDIR]\a.exe", When = when, After = after, Condition = condition },
            };
            var error = Record.Exception(() => InstallerBuilder.ValidateCustomActions(actions));
            if (ok) Assert.Null(error); else Assert.IsType<InvalidOperationException>(error);
        }
    }
}
