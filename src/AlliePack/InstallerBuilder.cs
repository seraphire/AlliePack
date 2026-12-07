using Microsoft.Extensions.FileSystemGlobbing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using WixSharp;
using WixSharp.CommonTasks;
using WixSharp.UI.WPF;
using YamlDotNet.Serialization;
using File = WixSharp.File;

namespace AlliePack
{
    public class InstallerBuilder
    {
        private readonly AlliePackConfig _config;
        private readonly PathResolver _resolver;
        private readonly SolutionResolver _solutionResolver;
        private readonly Options _options;

        // Signing for this run: null when --no-sign, or nothing at all can be signed.  The plan
        // lists the packaged files to sign and, once staged, where their copies are.
        private EffectiveSigning? _signing;
        private FileSigningPlan? _signPlan;
        private readonly IReadOnlyList<string> _activeFlags;

        private void Debug(string message) { if (_options.Debug) Console.WriteLine($"  [debug] {message}"); }

        public InstallerBuilder(AlliePackConfig config, PathResolver resolver, SolutionResolver solutionResolver, Options options, IReadOnlyList<string> activeFlags)
        {
            _config = config;
            _resolver = resolver;
            _solutionResolver = solutionResolver;
            _options = options;
            _activeFlags = activeFlags;
            // Signed copies go in one of these; keep them out of every glob, so a
            // recursive pattern picks up neither this build's copies nor the last's.
            _resolver.ExcludeFromGlobs(SigningStagingDir(exporting: false));
            if (_options.ExportWxs)
                _resolver.ExcludeFromGlobs(SigningStagingDir(exporting: true));
        }

        public void Build()
        {
            if (string.IsNullOrWhiteSpace(_config.Product.UpgradeCode))
                throw new InvalidOperationException(
                    "product.upgradeCode is required and must be a stable GUID. " +
                    "Add 'upgradeCode: <your-guid>' to the product: block in allie-pack.yaml. " +
                    "Generate one with: [System.Guid]::NewGuid() (PowerShell) or uuidgen (Linux/Mac).");

            // Resolve WiX tool location: YAML wixToolsPath > WIXSHARP_WIXLOCATION env var > WixSharp discovery.
            // If wixToolsPath contains an unresolved token (e.g. "[WixTools]" with no --define
            // supplied), treat it as absent so the env-var fallback can still apply.
            string? wixLocation = null;
            if (_config.WixToolsPath != null)
            {
                string resolved = _resolver.Resolve(_config.WixToolsPath);
                if (!resolved.Contains('['))          // fully resolved -- no remaining tokens
                    wixLocation = resolved;
                else
                    Debug($"wixToolsPath token not resolved: {resolved} -- falling back to env var");
            }
            wixLocation ??= Environment.GetEnvironmentVariable("WIXSHARP_WIXLOCATION");

            if (!string.IsNullOrEmpty(wixLocation))
            {
                // Prepend to PATH so this wix.exe is found before any system-installed version.
                string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                Environment.SetEnvironmentVariable("PATH", wixLocation + Path.PathSeparator + currentPath);
                if (_options.IsVerbose)
                    Console.WriteLine($"  wix tools: {wixLocation}");
            }
            else
            {
                Debug("wix tools: using PATH discovery (WIXSHARP_WIXLOCATION not set)");
            }

            // Tell WixSharp which WiX version to use.
            // Must pass Environment.CurrentDirectory (not wixLocation) because WixSharp's
            // GlobalWixVersion walks upward from CWD looking for .config/dotnet-tools.json.
            // Writing it into wixLocation (e.g. the dotnet tools dir) puts it somewhere
            // WixSharp never searches, leaving GlobalWixVersion null and causing wix.tools.csproj
            // to use version="*" which resolves to WiX 7.
            WixTools.SetWixVersion(Environment.CurrentDirectory, "5.0.2");
            WixExtension.UI.PreferredVersion   = "5.0.2";
            WixExtension.Util.PreferredVersion = "5.0.2";

            // Debug: dump resolved config
            if (_options.Debug)
            {
                Console.WriteLine($"  [debug] Wix Settings:");
                Console.WriteLine($"  [debug] WixTools.WixSharpToolDir      : {WixTools.WixSharpToolDir}");
                Console.WriteLine($"  [debug] WixTools.WixExtensionsDir     : {WixTools.WixExtensionsDir}");
                Console.WriteLine($"  [debug] WixTools.DtfWindowsInstaller  : {WixTools.DtfWindowsInstaller}");
                Console.WriteLine();

                string resolvedVer = _config.Product.Version.Resolve(_resolver);
                Console.WriteLine($"  [debug] product.name       : {_config.Product.Name}");
                Console.WriteLine($"  [debug] product.version    : {resolvedVer}");
                Console.WriteLine($"  [debug] product.platform   : {_config.Product.Platform}");
                Console.WriteLine($"  [debug] product.installScope: {_config.Product.InstallScope.Resolve(_activeFlags)}");
                Console.WriteLine($"  [debug] product.installDir : {_config.Product.InstallDir?.Resolve(_activeFlags) ?? "(default)"}");
                Console.WriteLine($"  [debug] product.upgradeCode: {_config.Product.UpgradeCode}");
                Console.WriteLine($"  [debug] ui.type            : {_config.Ui.Type}");
                Console.WriteLine($"  [debug] ui.allowInstallDirChange: {_config.Ui.AllowInstallDirChange}");
                Console.WriteLine($"  [debug] aliases ({_config.Aliases.Count}):");
                foreach (var a in _config.Aliases)
                    Console.WriteLine($"  [debug]   {a.Key}: -> {_resolver.Resolve(a.Value)}");
                if (_config.Variables.Count > 0)
                {
                    Console.WriteLine($"  [debug] variables ({_config.Variables.Count}):");
                    foreach (var p in _config.Variables)
                        Console.WriteLine($"  [debug]   [{p.Key}] = {p.Value} -> {_resolver.Resolve(p.Value)}");
                }
                Console.WriteLine($"  [debug] active flags: [{string.Join(", ", _activeFlags)}]");
                Console.WriteLine($"  [debug] yaml dir    : {_resolver.WorkingDirectory}");
            }

            var allFiles = new List<ResolvedFile>();
            foreach (var element in _config.Structure)
                allFiles.AddRange(ProcessElement(element));

            // Build WixSharp Feature objects and collect feature-tagged files
            var duplicateIds = _config.Features
                .GroupBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();
            if (duplicateIds.Any())
                throw new InvalidOperationException(
                    $"Duplicate feature id(s) in features: block: {string.Join(", ", duplicateIds)}. Each id must be unique.");

            var wixFeatures = new Dictionary<string, Feature>(StringComparer.OrdinalIgnoreCase);
            foreach (var fc in _config.Features)
            {
                var wixFeature = new Feature(fc.Name, fc.Description, fc.Default)
                {
                    Display = ParseFeatureDisplay(fc.Display)
                };
                wixFeatures[fc.Id] = wixFeature;

                foreach (var element in fc.Structure)
                {
                    var featureFiles = ProcessElement(element);
                    foreach (var f in featureFiles)
                        f.WixFeature = wixFeature;
                    allFiles.AddRange(featureFiles);
                }
            }

            // Deduplicate
            var uniqueFiles = DeduplicateFiles(allFiles);

            if (_options.Debug)
            {
                Console.WriteLine($"  [debug] files resolved: {uniqueFiles.Count}");
                foreach (var f in uniqueFiles)
                    Console.WriteLine($"  [debug]   {f.SourcePath}");
                Console.WriteLine($"  [debug]   -> destination paths:");
                foreach (var f in uniqueFiles)
                    Console.WriteLine($"  [debug]   {f.RelativeDestinationPath}");
            }

            // --- Signing plan.  Copies are staged now, before any WiX entity is built,
            // so everything downstream (the MSI, a kept .wxs, an exported .wxs) points
            // at the copies.  Signing itself happens just before the MSI is built. ---
            _signing = SigningHelper.ApplyOverrides(_config.Signing, _options);
            if (_signing != null)
            {
                _signPlan = SigningHelper.PlanFiles(CollectSignCandidates(uniqueFiles), _signing, _options.IsVerbose, _options.Strict);
                if (!_options.ReportOnly && !_signing.InPlace && _signPlan.Files.Count > 0)
                {
                    string stagingDir = SigningStagingDir(_options.ExportWxs);
                    SigningHelper.StageCopies(_signPlan, stagingDir);
                    Debug($"signing: staged {_signPlan.Files.Count} file(s) in {stagingDir}");
                    foreach (var f in uniqueFiles)
                        f.SourcePath = _signPlan.Map(f.SourcePath);
                }
            }

            var entities = new List<WixEntity>();

            // --- Scope resolution ---
            string rawInstallScope = _config.Product.InstallScope.Resolve(_activeFlags);
            string effectiveScope  = ComputeEffectiveScope(rawInstallScope);
            bool isMachine = effectiveScope.Equals("perMachine", StringComparison.OrdinalIgnoreCase);

            // --- installDir resolution ---
            bool is64 = _config.Product.Platform.Equals("x64", StringComparison.OrdinalIgnoreCase) || 
                        _config.Product.Platform.Equals("arm64", StringComparison.OrdinalIgnoreCase);
            bool isPerUser = effectiveScope.Equals("perUser", StringComparison.OrdinalIgnoreCase);

            string resolvedInstallDir = _config.Product.InstallDir?.Resolve(_activeFlags) ?? string.Empty;
            string defaultSubPath = _resolver.Tokens.Substitute(_config.Product.Manufacturer)
                                  + "\\" + _resolver.Tokens.Substitute(_config.Product.Name);
            string installPath = ResolveInstallPath(resolvedInstallDir, defaultSubPath, isPerUser, is64);

            if (isPerUser)
                ReportPerUserAdminRequirements(FindPerUserAdminRequirements(installPath), _options.Strict);
            
            Dir? rootDir = null;
            Dir? targetDir = null;

            string[] pathParts = installPath.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (pathParts.Length > 0 && pathParts[0].StartsWith("[") && pathParts[0].EndsWith("]"))
            {
                rootDir = new Dir(pathParts[0]);
                targetDir = rootDir;
                for (int i = 1; i < pathParts.Length; i++)
                {
                    var next = new Dir(pathParts[i]);
                    targetDir.Dirs = new[] { next };
                    targetDir = next;
                }
            }
            else
            {
                // Default WixSharp InstallDir behavior
                var idir = new InstallDir(installPath);
                rootDir = idir;
                targetDir = idir;
            }

            // Convert to WixSharp hierarchy
            var (hierarchy, fileMap) = ConvertResolvedFilesToEntities(uniqueFiles, installPath);
            foreach (var entity in hierarchy)
            {
                if (entity is Dir childDir) 
                {
                    targetDir.Dirs = (targetDir.Dirs ?? new Dir[0]).Concat(new[] { childDir }).ToArray();
                }
                else if (entity is File childFile) 
                {
                    targetDir.Files = (targetDir.Files ?? new File[0]).Concat(new[] { childFile }).ToArray();
                }
                else 
                {
                    entities.Add(entity);
                }
            }
            // Environment variables -- attached to INSTALLDIR so they
            // are installed/removed with the product.
            foreach (var ev in _config.Environment)
            {
                string evScope = ResolveEnvScope(ev, rawInstallScope, isMachine);
                bool isSystem = evScope.Equals("machine", StringComparison.OrdinalIgnoreCase);
                var envVar = new EnvironmentVariable(ev.Name, ev.Value.Resolve(_activeFlags))
                {
                    System = isSystem,
                    Permanent = false,
                    Part = ParseEnvVarPart(ev.Part),
                };
                targetDir.GenericItems = (targetDir.GenericItems ?? new IGenericEntity[0])
                    .Concat(new IGenericEntity[] { envVar }).ToArray();
            }

            // Registry values
            foreach (var reg in _config.Registry)
            {
                // Resolve [INSTALLDIR] and WiX properties in the value string.
                // WiX expands these at install time; we preserve any unresolved [Property]
                // tokens so they pass through to the generated XML intact.
                string rawValue = reg.Value.Resolve(_activeFlags);
                rawValue = rawValue.Replace("[INSTALLDIR]", "[INSTALLDIR]"); // passthrough -- WiX expands at runtime
                object typedValue = ParseRegistryValueData(rawValue, reg.Type);

                // Win64: per-entry override > platform default.
                // true  = write to 64-bit registry view (HKLM\SOFTWARE\...)
                // false = write to 32-bit/WOW64 view (HKLM\SOFTWARE\WOW6432Node\...)
                bool regWin64 = reg.Win64 ?? is64;

                var regValue = new RegValue(
                    ParseRegistryHive(reg.Root),
                    reg.Key,
                    reg.Name,
                    typedValue)
                {
                    Win64 = regWin64
                };

                // For types WixSharp can't infer from the CLR object alone, set explicitly.
                string? wixType = MapRegistryTypeName(reg.Type);
                if (wixType != null)
                    regValue.Type = wixType;

                entities.Add(regValue);
            }

            entities.Add(rootDir);

            // Process Shortcuts
            var shortcutRootDirs = new Dictionary<string, Dir>(StringComparer.OrdinalIgnoreCase);

            foreach (var s in _config.Shortcuts)
                AttachShortcut(s, installPath, isMachine, shortcutRootDirs, entities, fileMap);

            // Windows Services
            foreach (var svc in _config.Services)
            {
                string execPath = ResolvePath(svc.Executable, installPath);
                if (!fileMap.TryGetValue(execPath, out var svcFile))
                {
                    Console.WriteLine($"Warning: Service '{svc.Name}': executable not found in install tree: {svc.Executable}");
                    Console.WriteLine($"         (Resolved to: {execPath})");
                    Console.WriteLine($"         Ensure the executable is declared in structure: before services:");
                    continue;
                }

                svcFile.ServiceInstallers = (svcFile.ServiceInstallers ?? new IGenericEntity[0])
                    .Concat(new IGenericEntity[] { BuildServiceInstaller(svc) }).ToArray();

                if (_options.IsVerbose)
                    Console.WriteLine($"Service '{svc.Name}' -> {svc.Executable}");
            }

            // File groups -- a named directory from directories: (outside INSTALLDIR),
            // or a bracketed path written inline, which may be [INSTALLDIR] itself.
            var namedDirMap = _config.Directories
                .ToDictionary(d => d.Id, d => ResolveDirectoryPath(d, isMachine), StringComparer.OrdinalIgnoreCase);

            foreach (var group in _config.Groups)
            {
                if (!TryResolveGroupDestination(group.DestinationDir, namedDirMap, out var destPath))
                {
                    Console.WriteLine($"Warning: Group '{group.Id}' references unknown directory '{group.DestinationDir}'");
                    continue;
                }
                var groupRootDir = BuildGroupDir(group, destPath, targetDir, feature: null);
                if (groupRootDir != null) entities.Add(groupRootDir);
            }

            // Per-feature content
            foreach (var fc in _config.Features)
            {
                var wixFeature = wixFeatures[fc.Id];

                foreach (var ev in fc.Environment)
                {
                    string evScope = ResolveEnvScope(ev, rawInstallScope, isMachine);
                    bool isSystem = evScope.Equals("machine", StringComparison.OrdinalIgnoreCase);
                    var envVar = new EnvironmentVariable(ev.Name, ev.Value.Resolve(_activeFlags))
                    {
                        System = isSystem,
                        Permanent = false,
                        Part = ParseEnvVarPart(ev.Part),
                        Feature = wixFeature,
                    };
                    targetDir.GenericItems = (targetDir.GenericItems ?? new IGenericEntity[0])
                        .Concat(new IGenericEntity[] { envVar }).ToArray();
                }

                foreach (var reg in fc.Registry)
                {
                    string rawValue = reg.Value.Resolve(_activeFlags);
                    object typedValue = ParseRegistryValueData(rawValue, reg.Type);
                    bool regWin64 = reg.Win64 ?? is64;
                    var regValue = new RegValue(ParseRegistryHive(reg.Root), reg.Key, reg.Name, typedValue)
                    {
                        Win64 = regWin64,
                        Feature = wixFeature,
                    };
                    string? wixType = MapRegistryTypeName(reg.Type);
                    if (wixType != null) regValue.Type = wixType;
                    entities.Add(regValue);
                }

                foreach (var s in fc.Shortcuts)
                    AttachShortcut(s, installPath, isMachine, shortcutRootDirs, entities, fileMap, featureLabel: fc.Id);

                foreach (var svc in fc.Services)
                {
                    string execPath = ResolvePath(svc.Executable, installPath);
                    if (!fileMap.TryGetValue(execPath, out var svcFile))
                    {
                        Console.WriteLine($"Warning: Feature '{fc.Id}' service '{svc.Name}': executable not found in install tree: {svc.Executable}");
                        continue;
                    }

                    svcFile.ServiceInstallers = (svcFile.ServiceInstallers ?? new IGenericEntity[0])
                        .Concat(new IGenericEntity[] { BuildServiceInstaller(svc) }).ToArray();

                    if (_options.IsVerbose)
                        Console.WriteLine($"Feature '{fc.Id}' service '{svc.Name}' -> {svc.Executable}");
                }

                foreach (var group in fc.Groups)
                {
                    if (!TryResolveGroupDestination(group.DestinationDir, namedDirMap, out var destPath))
                    {
                        Console.WriteLine($"Warning: Feature '{fc.Id}' group '{group.Id}' references unknown directory '{group.DestinationDir}'");
                        continue;
                    }
                    var groupRootDir = BuildGroupDir(group, destPath, targetDir, wixFeature, featureLabel: fc.Id);
                    if (groupRootDir != null) entities.Add(groupRootDir);
                }
            }

            var project = new ManagedProject(_config.Product.Name, entities.ToArray());

            if (_config.Product.Platform.Equals("x64", StringComparison.OrdinalIgnoreCase))
            {
                project.Platform = Platform.x64;
            }
            else if (_config.Product.Platform.Equals("arm64", StringComparison.OrdinalIgnoreCase))
            {
                project.Platform = Platform.arm64;
            }

            string resolvedVersion = _config.Product.Version.Resolve(_resolver);

            project.GUID      = new Guid(_config.Product.UpgradeCode);
            project.ProductId = Guid.NewGuid();
            project.ControlPanelInfo.Manufacturer = _config.Product.Manufacturer;
            project.Description = _config.Product.Description;
            project.Version = new Version(resolvedVersion);

            if (!string.IsNullOrEmpty(_config.Product.Icon))
                project.ControlPanelInfo.ProductIcon = _resolver.Resolve(_config.Product.Icon!);

            // Add/Remove Programs detail lines.  WixSharp writes an ARP property per
            // non-empty value, so leaving one unset keeps that row off the entry.
            var arp = project.ControlPanelInfo;
            if (!string.IsNullOrWhiteSpace(_config.Product.Comments))
                arp.Comments = _config.Product.Comments;
            if (!string.IsNullOrWhiteSpace(_config.Product.Contact))
                arp.Contact = _config.Product.Contact;
            if (!string.IsNullOrWhiteSpace(_config.Product.HelpLink))
                arp.HelpLink = _config.Product.HelpLink;
            if (!string.IsNullOrWhiteSpace(_config.Product.SupportLink))
                arp.UrlInfoAbout = _config.Product.SupportLink;
            if (!string.IsNullOrWhiteSpace(_config.Product.UpdateLink))
                arp.UrlUpdateInfo = _config.Product.UpdateLink;

            if (_config.Product.MajorUpgrade)
                project.MajorUpgrade = new MajorUpgrade
                {
                    Schedule = UpgradeSchedule.afterInstallInitialize,
                    // MSI ignores the 4th version field when comparing, so builds that
                    // differ only there count as the same version; replace rather than
                    // install side by side.
                    AllowSameVersionUpgrades = true,
                    DowngradeErrorMessage = "A newer version of [ProductName] is already installed.",
                };

            // AttributesDefinition "Scope=..." never reached <Package> under WixSharp_wix4, so
            // every package defaulted to perMachine; set the typed property instead.
            project.Scope = ToWixInstallScope(effectiveScope);

            // Suppress "Ambiguous short name" warning as we are explicitly generating them
            // -sw1044: suppress "Ambiguous short name" (AlliePack generates explicit short names)
            // -sw5437: suppress "no longer necessary to define standard directory" (WiX 6 advisory, WixSharp emits these)
            string wixOptions = "-sw1044 -sw5437";

            // OSMF EULA acceptance is OPT-IN via the AcceptEula variable and never baked
            // into the WXS (WiX has no WXS-level acceptance anyway).  In msi mode we route
            // it to this build's wix.exe via -acceptEula; wxs mode emits it into build.ps1
            // (see WriteBuildScript).  When it is unset on a toolset that enforces it
            // (WiX 7+ -- v6 introduced the OSMF fee but does not block builds, and the
            // 'wix eula accept' command only exists on v7) we WARN but never auto-accept:
            // accepting a EULA must be explicit.
            string? acceptEula = ResolveAcceptEula();
            int? localWixMajor = GetLocalWixMajor();
            if (acceptEula == null)
            {
                if (localWixMajor is int m && m >= 7)
                    Console.WriteLine(
                        $"Warning: WiX v{m} requires OSMF EULA acceptance (WIX7015), but AcceptEula " +
                        $"is not set -- the generated build will not accept it.  Set it explicitly, e.g. " +
                        $"--define AcceptEula=wix{m}  (or  variables:\\n  AcceptEula: wix{m}  in the yaml).");
            }
            else if (localWixMajor is int mm && mm >= 7)
            {
                string id = acceptEula.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    ? $"wix{mm}"
                    : acceptEula;
                wixOptions += $" -acceptEula {id}";
            }

            project.WixOptions = wixOptions;

            // Configure installer UI.
            // ui: standard (default) -- built-in WiX dialog set; wix.exe supplies the dialogs,
            //     no WixSharp WPF assembly (WixSharp.UI.CA.dll) is needed.
            // ui: custom             -- WixSharp WPF EmbeddedUI; full WPF dialog stack.
            bool hasFeatures           = _config.Features.Any();
            bool hasLicense            = !string.IsNullOrEmpty(_config.Product.LicenseFile);
            bool useCustomUi           = string.Equals(_config.Ui.Type, "custom", StringComparison.OrdinalIgnoreCase);
            bool allowInstallDirChange = _config.Ui.AllowInstallDirChange;

            if (hasLicense)
                project.LicenceFile = _resolver.Resolve(_config.Product.LicenseFile!);

            if (useCustomUi)
            {
                // WixSharp WPF EmbeddedUI -- requires WixSharp.UI.CA.dll in the output directory.
                var ui = new ManagedUI();
                if (hasLicense)
                {
                    if (hasFeatures)
                        ui.InstallDialogs
                            .Add<WelcomeDialog>()
                            .Add<LicenceDialog>()
                            .Add<InstallDirDialog>()
                            .Add<FeaturesDialog>()
                            .Add<ProgressDialog>()
                            .Add<ExitDialog>();
                    else
                        ui.InstallDialogs
                            .Add<WelcomeDialog>()
                            .Add<LicenceDialog>()
                            .Add<InstallDirDialog>()
                            .Add<ProgressDialog>()
                            .Add<ExitDialog>();
                }
                else
                {
                    if (hasFeatures)
                        ui.InstallDialogs
                            .Add<WelcomeDialog>()
                            .Add<InstallDirDialog>()
                            .Add<FeaturesDialog>()
                            .Add<ProgressDialog>()
                            .Add<ExitDialog>();
                    else
                        ui.InstallDialogs
                            .Add<WelcomeDialog>()
                            .Add<InstallDirDialog>()
                            .Add<ProgressDialog>()
                            .Add<ExitDialog>();
                }
                ui.ModifyDialogs
                    .Add<MaintenanceTypeDialog>()
                    .Add<ProgressDialog>()
                    .Add<ExitDialog>();
                project.ManagedUI = ui;
            }
            else
            {
                // Standard WiX built-in dialog set -- no WixSharp.UI.CA.dll required.
                //
                // Matrix:
                //   features  allowDirChange  UI chosen          how the install dir is chosen
                //   --------  --------------  -----------------  -----------------------------------------
                //   yes       yes             WixUI_FeatureTree  Browse button on the feature tree
                //                                                (ConfigurableDirectory -- see below)
                //   yes       no              WixUI_FeatureTree  fixed (no Browse button)
                //   no        yes/license     WixUI_InstallDir   dedicated InstallDirDlg page
                //   no        no              WixUI_Minimal      fixed
                //
                // WixUI_FeatureTree's CustomizeDlg carries both the feature-selection tree AND
                // an install-location Browse button, so it covers the "features + dir change"
                // case on its own.  (WixUI_Mondo does NOT -- its feature tree is only reachable
                // via SetupTypeDlg's "Custom" path, and splicing InstallDirDlg into it bypasses
                // that, hiding feature selection entirely.)
                if (hasFeatures)
                    project.UI = WUI.WixUI_FeatureTree;
                else if (hasLicense || allowInstallDirChange)
                    project.UI = WUI.WixUI_InstallDir;
                else
                    project.UI = WUI.WixUI_Minimal;
            }

            // Suppress the LicenseAgreementDlg when no license file is configured,
            // otherwise WiX substitutes a Lorem ipsum placeholder.
            // The suppression is dialog-set specific because the predecessor of
            // LicenseAgreementDlg differs between dialog sets.
            //   FeatureTree (any set with features)        -> Welcome -> Customize
            //   InstallDir  (no features, dir change)      -> Welcome -> InstallDir
            //   Minimal (no features, no dir change)       -> WelcomeEulaDlg combines the
            //       license into the welcome page; it cannot be routed around, so a
            //       license-free Minimal installer still shows the placeholder.
            if (!hasLicense && !useCustomUi)
            {
                if (hasFeatures)
                {
                    // WixUI_FeatureTree: WelcomeDlg -> CustomizeDlg (skip license)
                    project.WixSourceGenerated += SuppressLicenseDialog;
                }
                else if (allowInstallDirChange)
                {
                    // WixUI_InstallDir (no features): WelcomeDlg -> InstallDirDlg
                    // (skip license, keep dir dialog)
                    project.WixSourceGenerated += SuppressLicenseDialogInstallDir;
                }
            }

            // Launch-on-exit checkbox, post-install runs, XML edits and UI artwork.
            // The actions reference installed files by File Id, so pin readable Ids on
            // those files now, before WixSharp generates the source.
            var pinnedFileIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? PinFileId(string path, string label)
            {
                string full = ResolvePath(path, installPath);
                if (!fileMap.TryGetValue(full, out var wf))
                {
                    Console.WriteLine($"Warning: {label}: file not found in install tree: {path} (Resolved to: {full})");
                    return null;
                }
                if (!pinnedFileIds.TryGetValue(full, out var id))
                {
                    id = "apFile" + (pinnedFileIds.Count + 1);
                    wf.Id = id;
                    pinnedFileIds[full] = id;
                }
                return id;
            }

            var extras = new InstallerExtras();
            if (_config.Ui.LaunchOnExit is LaunchOnExitConfig loe)
            {
                if (useCustomUi)
                    Console.WriteLine("Warning: ui.launchOnExit is only supported with ui: standard -- ignored.");
                else if (PinFileId(loe.File, "ui.launchOnExit") is string id)
                {
                    extras.LaunchOnExit = (id, loe.Text, loe.Args, loe.Checked);
                    if (loe.Text.Length > ExitDialogLayout.MaxTextLength)
                        Console.WriteLine($"Warning: ui.launchOnExit text is {loe.Text.Length} characters; " +
                            $"about {ExitDialogLayout.MaxTextLength} fit beside the Finish-page buttons, so it may be cut off.");
                }
            }
            ValidateCustomActions(_config.CustomActions);
            foreach (var ca in _config.CustomActions)
            {
                if (PinFileId(ca.File, "customActions") is string id)
                    extras.CustomActions.Add((id, ca.Args, ca.After,
                        IsWhenRemoved(ca) ? InstallerExtras.WhenRemoved
                            : string.IsNullOrWhiteSpace(ca.Condition) ? null : ca.Condition,
                        ca.Elevated, string.Equals(ca.OnError, "ignore", StringComparison.OrdinalIgnoreCase)));
            }
            foreach (var run in _config.RunAfterInstall)
            {
                if (PinFileId(run.File, "runAfterInstall") is string id)
                    extras.RunAfterInstall.Add((id, run.Args, run.Condition));
            }
            foreach (var edit in _config.XmlEdits)
            {
                if (PinFileId(edit.File, "xmlEdits") is string id)
                    extras.XmlEdits.Add((id, edit.Path, edit.Name, edit.Value));
            }
            ValidateFileAssociations(_config.FileAssociations);
            foreach (var fa in _config.FileAssociations)
            {
                string label = $"fileAssociations '{fa.Extension}'";
                if (!(PinFileId(fa.File, label) is string fileId)) continue;
                string? iconId = string.IsNullOrEmpty(fa.Icon) ? fileId : PinFileId(fa.Icon!, label + " icon");
                if (iconId == null) continue;
                extras.FileAssociations.Add(new FileAssociation
                {
                    Extension   = fa.Extension,
                    ProgId      = string.IsNullOrEmpty(fa.ProgId) ? fa.Extension : fa.ProgId!,
                    Description = fa.Description,
                    FileId      = fileId,
                    IconFileId  = iconId,
                    IconIndex   = fa.IconIndex,
                    ContentType = fa.ContentType,
                    Verbs       = fa.Verbs.Any()
                        ? fa.Verbs
                        : new List<FileAssociationVerbConfig> { new FileAssociationVerbConfig { Label = "&Open" } },
                });
            }
            ValidateCopyFiles(_config.CopyFiles);
            foreach (var cf in _config.CopyFiles)
            {
                if (PinFileId(cf.File, $"copyFiles '{cf.DestinationName}'") is string id)
                    extras.CopyFiles.Add((id, cf.SourceName, cf.DestinationName, cf.File));
            }
            ValidateRequirements(_config.Requires);
            extras.Requirements.AddRange(_config.Requires);
            ValidateOnlyIf(_config.Features, useCustomUi);
            foreach (var fc in _config.Features.Where(f => f.OnlyIf != null))
            {
                var wixFeature = wixFeatures[fc.Id];
                extras.OptionalFeatures.Add((() => wixFeature.Id, fc.OnlyIf!.File));
            }
            if (!useCustomUi)
            {
                if (!string.IsNullOrEmpty(_config.Ui.Banner))
                    extras.BannerBmp = Path.GetFullPath(_resolver.Resolve(_config.Ui.Banner!));
                if (!string.IsNullOrEmpty(_config.Ui.Dialog))
                    extras.DialogBmp = Path.GetFullPath(_resolver.Resolve(_config.Ui.Dialog!));
            }
            if (extras.XmlEdits.Any())
                project.Include(WixExtension.Util);
            if (extras.HasAny)
                project.WixSourceGenerated += extras.Apply;

            // WixUI_FeatureTree has no dedicated install-directory page; the destination
            // folder is chosen via the Browse button on the feature-selection tree, which
            // MSI only enables when the selected feature carries ConfigurableDirectory.
            // Emit it (pointing at INSTALLDIR) whenever the install location is meant to be
            // user-configurable.  Omitting it keeps the directory fixed -- which is exactly
            // what allowInstallDirChange:false should do.
            if (hasFeatures && allowInstallDirChange && !useCustomUi)
                project.WixSourceGenerated += MakeFeaturesConfigurable;

            // Raw WiX XML fragments -- escape hatch for anything AlliePack doesn't cover
            if (_config.Wix?.Fragments.Any() == true)
            {
                var fragments = _config.Wix.Fragments;
                project.WixSourceGenerated += document =>
                {
                    foreach (var fragment in fragments)
                    {
                        try
                        {
                            XElement xml;
                            if (!string.IsNullOrWhiteSpace(fragment.Inline))
                            {
                                xml = XElement.Parse(fragment.Inline);
                            }
                            else if (!string.IsNullOrWhiteSpace(fragment.File))
                            {
                                xml = XElement.Load(_resolver.Resolve(fragment.File!));
                            }
                            else continue;

                            document.Root!.Add(xml);
                            if (_options.IsVerbose)
                                Console.WriteLine($"  wix fragment injected: {xml.Name.LocalName}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Warning: failed to inject WiX fragment: {ex.Message}");
                        }
                    }
                };
            }

            // GAP-9: emit pure-WiX output when nothing needs the WixSharp managed runtime.
            // Registered after the fragment handler so injected fragments are seen by the
            // need detection; the strip is skipped automatically when any managed CA or
            // the ManagedUI stack is present.
            bool isVerbose = _options.IsVerbose;
            project.WixSourceGenerated += doc =>
            {
                if (StripWixSharpRuntime(doc))
                    Console.WriteLine("No managed custom actions detected -- WixSharp runtime CA stripped (pure-WiX output).");
                else if (isVerbose)
                    Console.WriteLine("  WixSharp runtime CA retained (managed CA or managed UI present).");
            };

            if (_options.ReportOnly)
            {
                GenerateReport(project, entities);
            }
            else if (_options.ExportWxs)
            {
                ExportWxsArtifact(project);
            }
            else
            {
                if (!string.IsNullOrEmpty(_options.OutputPath))
                {
                    // WixSharp uses OutFileName (no extension) + OutDir to control
                    // the output location.
                    string outDir  = Path.GetDirectoryName(Path.GetFullPath(_options.OutputPath)) ?? ".";
                    string outName = Path.GetFileNameWithoutExtension(_options.OutputPath);
                    project.OutDir      = outDir;
                    project.OutFileName = outName;
                }

                if (_options.KeepWxs || Environment.GetEnvironmentVariable("ALLIEPAK_KEEP_WXS") != null)
                    project.PreserveTempFiles = true;

                var signing = _signing;
                bool signFiles = _signPlan != null && _signPlan.Files.Count > 0;
                bool signPackage = signing != null && signing.SignPackage;
                if (signing != null && (signPackage || signFiles))
                {
                    Console.WriteLine($"Code signing (files: {SigningHelper.Name(signing.DefaultFileMode)}, " +
                                      $"package: {(signPackage ? "signed" : "not signed")})...");
                    SigningHelper.Prepare(signing, signFiles, _options.IsVerbose);
                }

                if (signFiles)
                {
                    Console.WriteLine(signing!.InPlace
                        ? "Signing packaged files in place..."
                        : $@"Signing packaged files (copies in obj\AlliePack\{_resolver.YamlFileStem}\signed)...");
                    SigningHelper.SignFiles(_signPlan!, signing.Provider, _resolver, _options.IsVerbose);
                }

                // A kept WXS needs its scripts beside it; otherwise they go with the build.
                bool keepScripts = project.PreserveTempFiles;
                string scriptDir = keepScripts
                    ? Path.GetFullPath(string.IsNullOrEmpty(project.OutDir) ? "." : project.OutDir)
                    : Path.Combine(Path.GetTempPath(), "AlliePack-" + Guid.NewGuid().ToString("N"));
                project.WixSourceGenerated += doc => InstallerExtras.MoveScriptsToFiles(doc, scriptDir, relative: false);

                string msiPath;
                try
                {
                    msiPath = project.BuildMsi();
                }
                finally
                {
                    if (!keepScripts && Directory.Exists(scriptDir))
                        Directory.Delete(scriptDir, true);
                }

                if (extras.LaunchOnExit != null && System.IO.File.Exists(msiPath))
                {
                    if (!ExitDialogLayout.MoveLaunchCheckBox(msiPath))
                        Console.WriteLine("Warning: ui.launchOnExit: ExitDialog has no OptionalCheckBox; checkbox not moved.");
                }

                if (signPackage)
                {
                    if (string.IsNullOrEmpty(msiPath) || !System.IO.File.Exists(msiPath))
                        Console.WriteLine($"Warning: Code signing skipped -- MSI not found at: {msiPath}");
                    else
                        SigningHelper.Sign(msiPath, signing!.Package, _resolver, _options.IsVerbose);
                }
            }
        }

        // -----------------------------------------------------------------------------------------
        // WXS export
        // -----------------------------------------------------------------------------------------

        /// <summary>
        /// Generates a portable WXS artifact directory containing:
        /// - The WXS source file with $(var.Version) as the version placeholder
        /// - WixSharp runtime DLLs needed to compile the WXS with wix.exe
        /// - build.ps1 that compiles the WXS to an MSI given a -Version parameter
        ///
        /// All source paths in the WXS are rewritten to be relative to the export directory.
        /// System-level WixSharp assets (WxL files, etc.) are copied into the export directory.
        /// </summary>
        private void ExportWxsArtifact(ManagedProject project)
        {
            string exportDir = GetExportDir();

            Directory.CreateDirectory(exportDir);
            Console.WriteLine($"Export directory: {exportDir}");

            string safeName = MakeSafeFileName(_config.Product.Name);

            // Route WixSharp output (CA DLLs, UI assets) to the export directory
            project.OutDir      = exportDir;
            project.OutFileName = safeName;

            string cwd = Directory.GetCurrentDirectory();
            XNamespace wixNs = "http://wixtoolset.org/schemas/v4/wxs";

            project.WixSourceGenerated += doc =>
            {
                var package = doc.Descendants(wixNs + "Package").FirstOrDefault();

                // Rewrite <Package Version="..."> to a WiX preprocessor variable so the
                // customer CI pipeline can supply the version at wix.exe compile time.
                package?.SetAttributeValue("Version", "$(var.Version)");

                // Remove the auto-generated ProductCode so WiX generates a fresh one at
                // each wix build invocation.  This keeps the committed WXS stable (no
                // random GUID changing every Milestone-deploy) while still ensuring every
                // built MSI gets a unique ProductCode -- which is what triggers the
                // Windows Installer major-upgrade logic to replace the old installation.
                // The UpgradeCode in allie.yaml remains the stable product-family identifier.
                package?.Attribute("ProductCode")?.Remove();

                // Rewrite all Source / SourceFile attributes to be relative to the export
                // directory.  WixSharp writes paths relative to CWD; we normalise them to
                // absolute first, then re-express them relative to the export dir.
                // System-level files (ProgramData, Windows dir) are copied into the export
                // directory so the artifact is self-contained for those assets.
                foreach (var element in doc.Descendants())
                {
                    RewriteSourceAttr(element, "Source",     cwd, exportDir);
                    RewriteSourceAttr(element, "SourceFile", cwd, exportDir);
                }

                // Shorten any identifiers that exceed the WiX 72-char soft limit (WIX1026).
                // WixSharp emits IDs like Component.<dll-name>_<crc> which can exceed 72
                // chars for long Microsoft.Extensions.* DLL names.  Build a deterministic
                // mapping (long -> short) and apply it to every attribute in the document so
                // that Component Id and ComponentRef Id stay in sync.
                ShortenLongIds(doc);

                // Remove auto-generated 8.3 ShortName attributes from File elements (WIX1044).
                // WixSharp generates these for long filenames but modern Windows does not need
                // them, and WiX warns when the auto-incremented suffix (~1, ~2, ...) makes the
                // short name ambiguous across multiple files in the same directory.
                StripShortNames(doc);

                // Mark the WixSharp root feature ("Complete") as required (AllowAbsent="no").
                // The root feature is where WixSharp places all top-level structure: items
                // (files not assigned to a named feature).  These are "always install" content
                // by design -- if something is optional it belongs in a features: entry, not
                // in top-level structure.  WixSharp defaults to AllowAbsent="yes", which
                // would let the user deselect core content like README.txt in the feature
                // tree UI.  Overriding to "no" enforces the intended semantics.
                RequireRootFeature(doc);

                InstallerExtras.MoveScriptsToFiles(doc, exportDir, relative: true);
            };

            // Generate the WXS.  WixSharp uses project.OutDir + project.OutFileName to
            // determine where to write the WXS and CA DLLs.  BuildWxs does NOT invoke
            // wix.exe -- it produces only the XML source file.
            Compiler.BuildWxs(project, Compiler.OutputType.MSI);

            string wxsPath = Path.Combine(exportDir, safeName + ".wxs");

            // WixSharp stages CA DLLs to the output directory regardless of whether the
            // generated WXS actually references them.  Scan the WXS and remove any that
            // aren't referenced so the export artifact only contains what the build needs.
            PruneUnreferencedCaDlls(wxsPath, exportDir);

            // Detect which WiX extensions the generated WXS requires by scanning it for
            // non-core namespaces.  We deliberately do NOT resolve, bundle, or validate the
            // extension DLLs here: the emitted build.ps1 adds them at the CLIENT's installed
            // WiX version at build time (see WriteBuildScript), which keeps this artifact
            // independent of the WiX version AlliePack itself runs -- an AlliePack on v5 can
            // target a client build on v7.  Bundling v5 DLLs here would only ship binaries a
            // newer toolset rejects.
            var extensions = DetectWixExtensions(wxsPath);

            // The MSI package architecture (Template summary) is set ONLY by the wix
            // build -arch switch in WiX v4+; there is no Package/@Platform attribute.
            // Derive it from the product platform so the emitted package bitness matches
            // the ProgramFiles(64)Folder root and component Bitness already in the WXS.
            string wixArch = _config.Product.Platform.Equals("x64", StringComparison.OrdinalIgnoreCase) ? "x64"
                : _config.Product.Platform.Equals("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64"
                : "x86";

            // Emit build.ps1.  Pass the extension PACKAGE IDS (not the bundled DLL file
            // names): the generated script resolves them against the CLIENT's installed
            // WiX version at build time, so an AlliePack running WiX v5 can still emit an
            // artifact the client compiles with WiX v7 -- the two versions never have to
            // match here.  (The .wix4 token is AlliePack-internal; the NuGet id is .wixext.)
            var extPackageIds = extensions.Select(e => e.Replace(".wix4", ".wixext")).ToList();
            var signParts = BuildSigningScriptParts(exportDir);
            WriteBuildScript(exportDir, safeName, extPackageIds, wixArch, ResolveAcceptEula(), signParts);

            // Build the example wix command for the summary
            string extArgsSummary = extPackageIds.Count > 0
                ? " " + string.Join(" ", extPackageIds.Select(e => $"-ext {e}"))
                : "";
            string exampleCmd = $"wix build {safeName}.wxs -arch {wixArch} -d Version=1.0.0.0{extArgsSummary} -o {safeName}-1.0.0.0.msi";

            // Summary
            Console.WriteLine();
            Console.WriteLine($"  {safeName}.wxs");
            Console.WriteLine($"  build.ps1");
            if (extensions.Count > 0)
                Console.WriteLine($"  Extensions bundled: {string.Join(", ", extensions)}");
            Console.WriteLine();
            Console.WriteLine("To build the MSI:");
            Console.WriteLine($"  cd \"{exportDir}\"");
            Console.WriteLine($"  .\\build.ps1 -Version 1.0.0.0");
            Console.WriteLine($"  {exampleCmd}");
        }

        private string SigningStagingDir(bool exporting) => exporting
            ? Path.Combine(GetExportDir(), "signed")
            : Path.Combine(_resolver.YamlDirectory, "obj", "AlliePack", _resolver.YamlFileStem, "signed");

        private string GetExportDir() =>
            !string.IsNullOrEmpty(_options.OutputPath)
                ? Path.GetFullPath(_options.OutputPath)
                : Path.GetFullPath(MakeExportDirName(_config.Product.Name));

        /// <summary>
        /// Every packaged file with the sign: of its entry: structure files (already
        /// resolved) and group files (resolved here; BuildGroupDir resolves them again).
        /// A group whose destination is unknown is left out, as BuildGroupDir skips it.
        /// </summary>
        private IEnumerable<(string Path, FileSignMode? Entry)> CollectSignCandidates(List<ResolvedFile> files)
        {
            foreach (var f in files)
            {
                yield return (f.SourcePath, f.SignMode);
                foreach (var m in f.DuplicateSignModes)
                    yield return (f.SourcePath, m);
            }

            var knownDirs = new HashSet<string>(_config.Directories.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
            var groups = _config.Groups.Concat(_config.Features.SelectMany(fc => fc.Groups));
            foreach (var g in groups)
            {
                string dest = (g.DestinationDir ?? string.Empty).Trim();
                if (!dest.StartsWith("[") && !knownDirs.Contains(dest))
                    continue;

                FileSignMode? mode = string.IsNullOrWhiteSpace(g.Sign)
                    ? (FileSignMode?)null
                    : SigningHelper.ParseFileMode(g.Sign!, $"sign: on group '{g.Id}'");
                foreach (var item in g.Files)
                    foreach (var p in _resolver.ResolveGlob(item.Source))
                        yield return (p, mode);
            }
        }

        /// <summary>
        /// Rewrites a single Source or SourceFile attribute on an element so its path is
        /// relative to <paramref name="exportDir"/> rather than relative to <paramref name="cwd"/>.
        /// Files that live in system directories (ProgramData, Windows) are copied into the
        /// export directory and referenced by filename only.
        /// </summary>
        /// <summary>
        /// Shortens WXS identifier attributes that exceed the WiX 72-character soft limit
        /// (warning WIX1026).  Builds a deterministic long-to-short mapping using a SHA256
        /// digest and applies it to every attribute in the document so that, for example,
        /// Component/@Id and ComponentRef/@Id remain consistent.
        /// </summary>
        internal static void ShortenLongIds(XDocument doc)
        {
            const int MaxLen = 72;

            // Pass 1: collect every over-length Id value and compute a stable short form.
            var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var elem in doc.Descendants())
            {
                var idAttr = elem.Attribute("Id");
                if (idAttr == null) continue;
                var id = idAttr.Value;
                if (id.Length > MaxLen && !mapping.ContainsKey(id))
                    mapping[id] = MakeShortId(id);
            }

            if (mapping.Count == 0) return;

            // Pass 2: apply mapping to every attribute whose value appears in the mapping.
            // This covers both Id= declarations and all *Ref= references (ComponentRef, etc.).
            // An Id can also appear inside a value: a formatted reference such as
            // RegistryValue/@Value="[LONGDIR]name", or a quoted argument in an inline script
            // custom action (copyFiles' apCopyCheck passes directory Ids as JScript strings).
            foreach (var elem in doc.Descendants())
            {
                foreach (var attr in elem.Attributes().ToList())
                {
                    if (mapping.TryGetValue(attr.Value, out var shortId))
                        attr.SetValue(shortId);
                    else if (attr.Value.Contains("["))
                        attr.SetValue(mapping.Aggregate(attr.Value,
                            (v, m) => v.Replace("[" + m.Key + "]", "[" + m.Value + "]")));
                }

                if (elem.Name.LocalName == "CustomAction" && elem.Attribute("Script") != null)
                {
                    string script = elem.Value;
                    string shortened = mapping.Aggregate(script,
                        (v, m) => v.Replace("\"" + m.Key + "\"", "\"" + m.Value + "\""));
                    if (shortened != script)
                        elem.ReplaceNodes(new XCData(shortened));
                }
            }
        }

        /// <summary>
        /// Produces a stable identifier under 72 chars by hashing the original value with
        /// SHA256 and encoding the first 12 bytes as a lowercase hex string.
        /// Format: "cmp_" + 24 hex chars = 28 chars total.
        /// The "cmp_" prefix is distinct from WixSharp's "Component." prefix so there is
        /// no risk of colliding with non-truncated identifiers.
        /// </summary>
        private static string MakeShortId(string original)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(original));
            return "cmp_" + BitConverter.ToString(bytes, 0, 12).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// Removes the auto-generated <c>ShortName</c> attribute from all <c>File</c> elements
        /// in the WXS document.  WixSharp derives 8.3 short names for long filenames, but when
        /// many files share the same prefix (e.g. "Microsoft.Extensions.*"), WiX assigns
        /// sequential suffixes (MICROS~1.DLL, MICROS~2.DLL, ...) and then warns WIX1044 that
        /// these are ambiguous.  Modern Windows targets do not need 8.3 names, so the safest
        /// fix is to omit <c>ShortName</c> entirely and let Windows manage short-name generation
        /// (or skip it when 8.3 support is disabled on the target volume, which is typical).
        /// </summary>
        private static void StripShortNames(XDocument doc)
        {
            foreach (var elem in doc.Descendants())
            {
                elem.Attribute("ShortName")?.Remove();
            }
        }

        /// <summary>
        /// Removes the WixSharp managed-runtime scaffolding from the generated WXS when
        /// nothing in the document actually depends on it (GAP-9), yielding pure-WiX
        /// output with no <c>WixSharp.CA.dll</c> dependency.  WixSharp's
        /// <c>Compiler.BuildWxs</c> emits this scaffolding unconditionally; for installers
        /// with no managed custom actions it is dead weight that bloats the MSI and -- in
        /// the committed-export workflow -- churns on every run because the DLL is
        /// non-deterministic (GAP-8).
        /// <para>
        /// Detection is need-based at the artifact level, not a feature checklist.  The
        /// runtime is KEPT (no changes made) when any of the following is present:
        /// </para>
        /// <list type="bullet">
        ///   <item>A <c>CustomAction</c> other than the init action references the
        ///     <c>WixSharp.CA.dll</c> binary (e.g. the ManagedUI <c>CancelRequestHandler</c>).</item>
        ///   <item>Any other managed CA assembly (<c>*.CA.dll</c> binary) -- managed custom
        ///     actions rely on the WixSharp runtime init.</item>
        ///   <item>An <c>EmbeddedUI</c> element (the <c>ui: custom</c> WPF dialog stack).</item>
        /// </list>
        /// <para>
        /// When stripped, the following are removed: the <c>WixSharp_InitRuntime_Action</c>
        /// custom action, its sequence <c>Custom</c> entries, the backing <c>Binary</c>,
        /// and the <c>Software\WixSharp\Used</c> registry markers.  A marker that served
        /// as its component's KeyPath is replaced by promoting <c>KeyPath="yes"</c> onto
        /// the component's first <c>File</c>; components with no file (e.g.
        /// <c>CreateFolder</c>-only) fall back to the directory keypath by omission.
        /// </para>
        /// </summary>
        /// <returns><c>true</c> when the scaffolding was stripped; <c>false</c> when the
        /// runtime is needed (or absent) and the document was left untouched.</returns>
        internal static bool StripWixSharpRuntime(XDocument doc)
        {
            XNamespace wixNs = "http://wixtoolset.org/schemas/v4/wxs";
            const string initActionId = "WixSharp_InitRuntime_Action";

            static string? FileNameOf(string? path)
                => string.IsNullOrEmpty(path) ? null : Path.GetFileName(path);

            var binaries = doc.Descendants(wixNs + "Binary").ToList();

            var runtimeBinaries = binaries
                .Where(b => string.Equals(FileNameOf(b.Attribute("SourceFile")?.Value),
                                          "WixSharp.CA.dll", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (!runtimeBinaries.Any())
                return false;   // nothing to strip (already pure, or unexpected shape)

            var runtimeBinaryIds = runtimeBinaries
                .Select(b => b.Attribute("Id")?.Value)
                .Where(id => id != null)
                .ToHashSet(StringComparer.Ordinal);

            // --- Need detection -------------------------------------------------------

            // 1. Any CA referencing the runtime binary other than the init action itself
            //    (ManagedUI's CancelRequestHandler, or anything injected via wix fragments).
            var runtimeCas = doc.Descendants(wixNs + "CustomAction")
                .Where(ca => runtimeBinaryIds.Contains(ca.Attribute("BinaryRef")?.Value ?? ""))
                .ToList();

            if (runtimeCas.Any(ca => ca.Attribute("Id")?.Value != initActionId))
                return false;

            // 2. Any other managed CA assembly -- managed CAs depend on the runtime init.
            bool otherManagedCa = binaries
                .Except(runtimeBinaries)
                .Any(b => (FileNameOf(b.Attribute("SourceFile")?.Value) ?? "")
                              .EndsWith(".CA.dll", StringComparison.OrdinalIgnoreCase));
            if (otherManagedCa)
                return false;

            // 3. Managed UI (ui: custom) -- the WPF dialog stack needs the managed runtime.
            if (doc.Descendants(wixNs + "EmbeddedUI").Any())
                return false;

            // --- Strip ----------------------------------------------------------------

            // Sequence entries (InstallExecuteSequence / InstallUISequence) for the init CA.
            foreach (var custom in doc.Descendants(wixNs + "Custom")
                         .Where(c => c.Attribute("Action")?.Value == initActionId)
                         .ToList())
            {
                var sequence = custom.Parent;
                custom.Remove();
                if (sequence != null && !sequence.HasElements)
                    sequence.Remove();
            }

            foreach (var ca in runtimeCas) ca.Remove();
            foreach (var bin in runtimeBinaries) bin.Remove();

            // "WixSharp was here" registry markers.  WixSharp marks the RegistryValue as
            // the component KeyPath, so removal must hand the keypath to the component's
            // file (explicit KeyPath="yes") or, for file-less components, to the directory
            // (valid by omission for CreateFolder-only components).
            foreach (var regKey in doc.Descendants(wixNs + "RegistryKey")
                         .Where(rk => string.Equals(rk.Attribute("Key")?.Value,
                                                    @"Software\WixSharp\Used",
                                                    StringComparison.OrdinalIgnoreCase))
                         .ToList())
            {
                var component = regKey.Parent;
                bool wasKeyPath = regKey.Descendants(wixNs + "RegistryValue")
                    .Any(rv => rv.Attribute("KeyPath")?.Value == "yes");

                regKey.Remove();

                if (wasKeyPath && component != null)
                {
                    bool hasKeyPath = component.Descendants()
                        .Any(e => e.Attribute("KeyPath")?.Value == "yes");
                    var firstFile = component.Elements(wixNs + "File").FirstOrDefault();
                    if (!hasKeyPath && firstFile != null)
                        firstFile.SetAttributeValue("KeyPath", "yes");
                }
            }

            return true;
        }

        /// <summary>
        /// Injects <c>Publish</c> elements into the WXS <c>UI</c> block to bypass the
        /// <c>LicenseAgreementDlg</c> in <c>WixUI_FeatureTree</c> when no license file is
        /// configured.  Without this override WiX substitutes a Lorem ipsum placeholder.
        /// <para>
        /// The built-in dialog transitions (Order=1) are:
        ///   WelcomeDlg → LicenseAgreementDlg → CustomizeDlg.
        /// The injected transitions (Order=2) short-circuit that:
        ///   WelcomeDlg → CustomizeDlg (forward), CustomizeDlg → WelcomeDlg (back).
        /// </para>
        /// </summary>
        private static EnvVarPart ParseEnvVarPart(string? part)
        {
            switch ((part ?? "all").ToLowerInvariant())
            {
                case "all":   return EnvVarPart.all;
                case "first": return EnvVarPart.first;
                case "last":  return EnvVarPart.last;
                default:
                    throw new InvalidOperationException($"environment part '{part}' must be all, first or last.");
            }
        }

        internal static void SuppressLicenseDialog(XDocument doc)
        {
            XNamespace wix = "http://wixtoolset.org/schemas/v4/wxs";

            // Find the Package element -- all UI content lives inside it.
            var package = doc.Descendants(wix + "Package").FirstOrDefault();
            if (package == null) return;

            // Locate an existing <UI> element or create one.
            var ui = package.Elements(wix + "UI").FirstOrDefault();
            if (ui == null)
            {
                ui = new XElement(wix + "UI");
                package.Add(ui);
            }

            // WelcomeDlg Next -> CustomizeDlg (skip LicenseAgreementDlg).
            // WiX 5 uses Condition= attribute; inner text ("1") is no longer valid (WIX0400).
            ui.Add(new XElement(wix + "Publish",
                new XAttribute("Dialog",    "WelcomeDlg"),
                new XAttribute("Control",   "Next"),
                new XAttribute("Event",     "NewDialog"),
                new XAttribute("Value",     "CustomizeDlg"),
                new XAttribute("Order",     "2"),
                new XAttribute("Condition", "1")));

            // CustomizeDlg Back -> WelcomeDlg (skip LicenseAgreementDlg on the way back).
            ui.Add(new XElement(wix + "Publish",
                new XAttribute("Dialog",    "CustomizeDlg"),
                new XAttribute("Control",   "Back"),
                new XAttribute("Event",     "NewDialog"),
                new XAttribute("Value",     "WelcomeDlg"),
                new XAttribute("Order",     "2"),
                new XAttribute("Condition", "1")));
        }

        /// <summary>
        /// Same as <see cref="SuppressLicenseDialog"/> but for any dialog set whose flow is
        /// <c>WelcomeDlg -> LicenseAgreementDlg -> InstallDirDlg</c> -- i.e. both
        /// <c>WixUI_InstallDir</c> (no features) and <c>WixUI_Mondo</c> (features).
        /// This override short-circuits the license dialog while leaving InstallDirDlg in place.
        /// </summary>
        internal static void SuppressLicenseDialogInstallDir(XDocument doc)
        {
            XNamespace wix = "http://wixtoolset.org/schemas/v4/wxs";

            var package = doc.Descendants(wix + "Package").FirstOrDefault();
            if (package == null) return;

            var ui = package.Elements(wix + "UI").FirstOrDefault();
            if (ui == null)
            {
                ui = new XElement(wix + "UI");
                package.Add(ui);
            }

            // WelcomeDlg Next -> InstallDirDlg (skip LicenseAgreementDlg).
            ui.Add(new XElement(wix + "Publish",
                new XAttribute("Dialog",    "WelcomeDlg"),
                new XAttribute("Control",   "Next"),
                new XAttribute("Event",     "NewDialog"),
                new XAttribute("Value",     "InstallDirDlg"),
                new XAttribute("Order",     "2"),
                new XAttribute("Condition", "1")));

            // InstallDirDlg Back -> WelcomeDlg (skip LicenseAgreementDlg on the way back).
            ui.Add(new XElement(wix + "Publish",
                new XAttribute("Dialog",    "InstallDirDlg"),
                new XAttribute("Control",   "Back"),
                new XAttribute("Event",     "NewDialog"),
                new XAttribute("Value",     "WelcomeDlg"),
                new XAttribute("Order",     "2"),
                new XAttribute("Condition", "1")));

            // InstallDirDlg's PathEdit control binds to WIXUI_INSTALLDIR.  WixSharp only
            // emits that property for its native WixUI_InstallDir set, not for WixUI_Mondo
            // into which this reroute splices InstallDirDlg -- without it MSI raises error
            // 2819 the moment the dialog renders in full-UI mode.
            EnsureInstallDirProperty(doc);
        }

        /// <summary>
        /// Ensures the <c>WIXUI_INSTALLDIR</c> property is defined so that
        /// <c>InstallDirDlg</c>'s <c>PathEdit</c> control has a backing property.
        /// Without it MSI raises error 2819 ("Control [3] on dialog [2] needs a property
        /// linked to it") when the dialog renders in full UI; silent installs are
        /// unaffected because the dialog is never shown.  The value <c>INSTALLDIR</c>
        /// matches WixSharp's <c>Compiler.AutoGeneration.InstallDirDefaultId</c>.
        /// Idempotent: does nothing if the property already exists (e.g. WixSharp emits
        /// it for the native <c>WixUI_InstallDir</c> set).
        /// </summary>
        internal static void EnsureInstallDirProperty(XDocument doc)
        {
            XNamespace wix = "http://wixtoolset.org/schemas/v4/wxs";

            var package = doc.Descendants(wix + "Package").FirstOrDefault();
            if (package == null) return;

            bool exists = doc.Descendants(wix + "Property")
                .Any(p => p.Attribute("Id")?.Value == "WIXUI_INSTALLDIR");
            if (exists) return;

            package.Add(new XElement(wix + "Property",
                new XAttribute("Id",    "WIXUI_INSTALLDIR"),
                new XAttribute("Value", "INSTALLDIR")));
        }

        /// <summary>
        /// Adds <c>ConfigurableDirectory="INSTALLDIR"</c> to every visible feature so that
        /// <c>WixUI_FeatureTree</c>'s <c>CustomizeDlg</c> shows an enabled <c>Browse…</c> button,
        /// letting the user retarget the install location.  Without it the button is greyed out
        /// and the directory is fixed.  <c>INSTALLDIR</c> matches WixSharp's
        /// <c>Compiler.AutoGeneration.InstallDirDefaultId</c> and is an uppercase public property,
        /// as <c>ConfigurableDirectory</c> requires.
        /// <para>
        /// WixSharp's hidden root feature (<c>"Complete"</c>) and any other <c>Display="hidden"</c>
        /// feature are skipped: a hidden feature never appears in the tree, so a Browse button on
        /// it would be unreachable.  Idempotent per feature -- an existing ConfigurableDirectory is
        /// left untouched.
        /// </para>
        /// </summary>
        internal static void MakeFeaturesConfigurable(XDocument doc)
        {
            XNamespace wix = "http://wixtoolset.org/schemas/v4/wxs";

            foreach (var feature in doc.Descendants(wix + "Feature"))
            {
                if (feature.Attribute("Id")?.Value == "Complete") continue;
                if (feature.Attribute("Display")?.Value == "hidden") continue;
                if (feature.Attribute("ConfigurableDirectory") != null) continue;

                feature.SetAttributeValue("ConfigurableDirectory", "INSTALLDIR");
            }
        }

        /// <summary>
        /// Sets <c>AllowAbsent="no"</c> and <c>Display="hidden"</c> on WixSharp's root
        /// feature (always named <c>"Complete"</c>).  Top-level <c>structure:</c> items --
        /// files not assigned to any named feature -- land in "Complete" by WixSharp
        /// convention.  These represent always-install content (e.g. README, core
        /// directories).
        /// <list type="bullet">
        ///   <item><c>AllowAbsent="no"</c> -- prevents the user from deselecting the feature.</item>
        ///   <item><c>Display="hidden"</c> -- removes it from the feature-tree UI entirely so
        ///     the user only sees the named optional features (services), not an ambiguous
        ///     "Complete" entry at the bottom of the list.</item>
        /// </list>
        /// Named optional features retain their own <c>AllowAbsent</c> and <c>Display</c>.
        /// </summary>
        private static void RequireRootFeature(XDocument doc)
        {
            var rootFeature = doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Feature"
                                  && e.Attribute("Id")?.Value == "Complete");
            if (rootFeature == null) return;

            rootFeature.SetAttributeValue("AllowAbsent", "no");
            rootFeature.SetAttributeValue("Display", "hidden");
        }

        private static void RewriteSourceAttr(XElement element, string attrName, string cwd, string exportDir)
        {
            var attr = element.Attribute(attrName);
            if (attr == null || string.IsNullOrWhiteSpace(attr.Value)) return;

            string raw = attr.Value;

            // Resolve to absolute path (WixSharp writes paths relative to CWD)
            string abs = Path.IsPathRooted(raw)
                ? Path.GetFullPath(raw)
                : Path.GetFullPath(Path.Combine(cwd, raw));

            string newPath;

            if (abs.StartsWith(exportDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || string.Equals(abs, exportDir, StringComparison.OrdinalIgnoreCase))
            {
                // Already inside the export directory -- express as path relative to export dir
                newPath = abs.Substring(exportDir.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            else if (IsSystemPath(abs))
            {
                // System asset (e.g. WixUI_en-US.wxl from ProgramData) -- copy alongside WXS
                string dest = Path.Combine(exportDir, Path.GetFileName(abs));
                if (System.IO.File.Exists(abs) && !System.IO.File.Exists(dest))
                    System.IO.File.Copy(abs, dest);
                newPath = Path.GetFileName(abs);
            }
            else
            {
                // Source file (application binary, config, etc.) -- relative path from export dir
                newPath = MakeRelativePath(exportDir, abs);
            }

            attr.SetValue(newPath);
        }

        private static bool IsSystemPath(string absPath)
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string windows     = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return absPath.StartsWith(programData, StringComparison.OrdinalIgnoreCase)
                || absPath.StartsWith(windows,     StringComparison.OrdinalIgnoreCase);
        }

        private static void PruneUnreferencedCaDlls(string wxsPath, string exportDir)
        {
            XNamespace wixNs = "http://wixtoolset.org/schemas/v4/wxs";
            var doc = XDocument.Load(wxsPath);

            var referenced = doc.Descendants(wixNs + "Binary")
                .Select(e => e.Attribute("SourceFile")?.Value)
                .Where(v => v != null && v.EndsWith(".CA.dll", StringComparison.OrdinalIgnoreCase))
                .Select(v => Path.GetFileName(v!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (string dll in Directory.GetFiles(exportDir, "*.CA.dll"))
            {
                if (!referenced.Contains(Path.GetFileName(dll)))
                    System.IO.File.Delete(dll);
            }

            // CustomAction.config is the .NET host config WixSharp stages alongside its
            // CA DLLs.  With no CA DLL left in the artifact it serves no purpose.
            if (referenced.Count == 0)
            {
                string caConfig = Path.Combine(exportDir, "CustomAction.config");
                if (System.IO.File.Exists(caConfig))
                    System.IO.File.Delete(caConfig);
            }
        }

        /// <summary>Computes a path relative from <paramref name="fromDir"/> to <paramref name="toPath"/>.</summary>
        private static string MakeRelativePath(string fromDir, string toPath)
        {
            if (!fromDir.EndsWith(Path.DirectorySeparatorChar.ToString()))
                fromDir += Path.DirectorySeparatorChar;
            var fromUri = new Uri(fromDir);
            var toUri   = new Uri(toPath);
            if (fromUri.Scheme != toUri.Scheme) return toPath;   // different drives, etc.
            var rel = fromUri.MakeRelativeUri(toUri);
            return Uri.UnescapeDataString(rel.ToString())
                      .Replace('/', Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Produces a safe file-system name from the product name.
        /// Strips invalid filename characters and replaces spaces with hyphens.
        /// </summary>
        private static string MakeSafeFileName(string productName)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            return new string(productName
                .Select(c => invalid.Contains(c) ? '-' : c == ' ' ? '-' : c)
                .ToArray());
        }

        private static string MakeExportDirName(string productName)
            => MakeSafeFileName(productName) + "-wxs";

        /// <summary>
        /// Maps WiX extension XML namespace URIs to their extension package names.
        /// Used to detect which -ext flags are needed when compiling an exported WXS.
        /// </summary>
        private static readonly Dictionary<string, string> _wixExtensionMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["http://wixtoolset.org/schemas/v4/wxs/util"]      = "WixToolset.Util.wix4",
                ["http://wixtoolset.org/schemas/v4/wxs/firewall"]   = "WixToolset.Firewall.wix4",
                ["http://wixtoolset.org/schemas/v4/wxs/iis"]        = "WixToolset.Iis.wix4",
                ["http://wixtoolset.org/schemas/v4/wxs/netfx"]      = "WixToolset.NetFx.wix4",
                ["http://wixtoolset.org/schemas/v4/wxs/sql"]        = "WixToolset.Sql.wix4",
                ["http://wixtoolset.org/schemas/v4/wxs/ui"]         = "WixToolset.UI.wix4",
                ["http://wixtoolset.org/schemas/v4/wxs/bal"]        = "WixToolset.BootstrapperApplications.wix4",
            };

        /// <summary>
        /// Locates the compiled DLL for a WiX extension package in the user's wix extension
        /// cache (~/.wix/extensions/).  Returns null if not found.
        ///
        /// WiX stores extension DLLs at:
        ///   %USERPROFILE%\.wix\extensions\{wixextName}\{version}\wixext5\{wixextName}.dll
        /// where {wixextName} is the package name with ".wix4" replaced by ".wixext".
        /// </summary>
        private static string? FindWixExtensionDll(string packageName)
        {
            // Map NuGet package name to the on-disk directory/DLL name
            // WixToolset.Util.wix4  ->  WixToolset.Util.wixext
            string wixextName = packageName.Replace(".wix4", ".wixext");

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string extDir = Path.Combine(userProfile, ".wix", "extensions", wixextName);
            if (!Directory.Exists(extDir)) return null;

            // Find the highest v5-compatible version: look only in wixext5/ subdirectories.
            // wixext6/ DLLs require WixToolset.Extensibility v6 and cannot be loaded by wix.exe v5.
            // Sort version directory names as Version objects so "5.0.10" > "5.0.9" (not string order).
            var versionDirs = Directory.GetDirectories(extDir)
                                       .Select(d => new { Path = d, Name = Path.GetFileName(d) })
                                       .Select(x => new {
                                           x.Path,
                                           Ver = Version.TryParse(x.Name, out var v) ? v : null
                                       })
                                       .Where(x => x.Ver != null)
                                       .OrderByDescending(x => x.Ver)
                                       .Select(x => x.Path)
                                       .ToArray();

            foreach (var vDir in versionDirs)
            {
                // Only use wixext5/ -- wix.exe v5 cannot load v6 extension assemblies
                string dll = Path.Combine(vDir, "wixext5", wixextName + ".dll");
                if (System.IO.File.Exists(dll)) return dll;
            }
            return null;
        }

        /// <summary>
        /// Locates wix.exe on the current machine: checks PATH first, then the default
        /// .NET global tools location (<c>%USERPROFILE%\.dotnet\tools\wix.exe</c>).
        /// Returns null if wix.exe cannot be found.
        /// </summary>
        private static string? FindWixExe()
        {
            // 1. Check PATH (standard developer environment and CI agents)
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("where", "wix")
                {
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null)
                {
                    var first = p.StandardOutput.ReadLine()?.Trim();
                    p.WaitForExit();
                    if (p.ExitCode == 0 && !string.IsNullOrEmpty(first) && System.IO.File.Exists(first))
                        return first;
                }
            }
            catch { /* PATH lookup unavailable -- fall through */ }

            // 2. Default location when WiX v5 is installed as a .NET global tool
            string dotnetTools = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dotnet", "tools", "wix.exe");
            if (System.IO.File.Exists(dotnetTools))
                return dotnetTools;

            return null;
        }

        /// <summary>
        /// Runs <c>wix extension add {packageName}</c> to install a WiX extension into the
        /// user's global extension cache (<c>~/.wix/extensions/</c>).
        /// Prints the command output to the console and returns true if it succeeded.
        /// </summary>
        private static bool TryAddWixExtension(string wixExe, string packageName)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(wixExe, $"extension add {packageName}")
                {
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return false;

                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                p.WaitForExit();

                if (!string.IsNullOrWhiteSpace(stdout)) Console.WriteLine(stdout.TrimEnd());
                if (!string.IsNullOrWhiteSpace(stderr)) Console.Error.WriteLine(stderr.TrimEnd());
                return p.ExitCode == 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  wix extension add failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Reads a generated WXS file and returns the list of WiX extension package names
        /// required to compile it (detected by matching element/attribute namespace URIs).
        /// </summary>
        private static List<string> DetectWixExtensions(string wxsPath)
        {
            var found = new List<string>();
            try
            {
                var doc = XDocument.Load(wxsPath);
                // Check namespace declarations and element namespaces
                var namespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var el in doc.Descendants())
                {
                    namespaces.Add(el.Name.NamespaceName);
                    foreach (var attr in el.Attributes().Where(a => a.IsNamespaceDeclaration))
                        namespaces.Add(attr.Value);
                }
                foreach (var ns in namespaces)
                    if (_wixExtensionMap.TryGetValue(ns, out string ext) && !found.Contains(ext))
                        found.Add(ext);
            }
            catch { /* best-effort; missing extensions will surface at wix build time */ }
            return found;
        }

        /// <summary>
        /// Writes a build.ps1 script into <paramref name="exportDir"/> that compiles the WXS
        /// to an MSI using wix.exe.  The script must be run from (or will Push-Location to)
        /// the export directory so the relative source paths in the WXS resolve correctly.
        /// </summary>
        /// <summary>
        /// The opt-in OSMF EULA acceptance value, from the AcceptEula variable (yaml
        /// variables: or --define).  Returns null when unset -- in which case nothing
        /// is propagated.  "auto" means "accept whatever major the toolset reports";
        /// any other value is a literal EULA id (e.g. wix7).
        /// </summary>
        private string? ResolveAcceptEula()
        {
            return _resolver.Tokens.TryGetValue("AcceptEula", out var v) && !string.IsNullOrWhiteSpace(v)
                ? v.Trim()
                : null;
        }

        /// <summary>
        /// Best-effort major version of the local wix.exe (used to warn about missing
        /// EULA acceptance and to decide msi-mode -acceptEula).  Null if wix is not found
        /// or the version cannot be parsed.
        /// </summary>
        private static int? GetLocalWixMajor()
        {
            try
            {
                string? wixExe = FindWixExe();
                if (wixExe == null) return null;
                var psi = new System.Diagnostics.ProcessStartInfo(wixExe, "--version")
                {
                    UseShellExecute        = false,
                    CreateNoWindow         = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p == null) return null;
                string outp = p.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit();
                string sem = outp.Split('+')[0].Trim();
                string major = sem.Split('.').FirstOrDefault() ?? "";
                return int.TryParse(major, out var m) ? m : (int?)null;
            }
            catch { return null; }
        }

        /// <summary>The signing pieces of build.ps1; all empty when nothing is signed.</summary>
        internal sealed class SigningScriptParts
        {
            internal string Params    { get; set; } = string.Empty;  // extra param() entries
            internal string PreBuild  { get; set; } = string.Empty;  // copy and sign files
            internal string PostBuild { get; set; } = string.Empty;  // sign the MSI
        }

        internal static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

        /// <summary>
        /// Export never signs.  build.ps1 copies the planned files from their sources
        /// into signed\ (the copies the WXS points at), signs them, builds, then signs
        /// the MSI, on the machine that runs it.  Only the thumbprint provider and the
        /// automatic choice are supported there; for pfx, azure or command it copies
        /// and says signing is left to the caller.
        /// </summary>
        private SigningScriptParts BuildSigningScriptParts(string exportDir)
        {
            var sig = _signing;
            IReadOnlyList<SignCandidate> files = _signPlan?.Files ?? new List<SignCandidate>();
            if (sig == null || (!sig.SignPackage && files.Count == 0))
                return new SigningScriptParts();

            var rows = files.Select(f => (MakeRelativePath(exportDir, f.Source),
                                          MakeRelativePath(exportDir, f.Path),
                                          SigningHelper.Name(f.Mode))).ToList();
            return ComposeSigningScript(rows, sig.Provider, sig.SignPackage ? sig.Package : null,
                                        sig.PackageInherits, sig.PackageTimestampUrl);
        }

        private static bool ScriptSupports(SigningConfig p) =>
            string.IsNullOrEmpty(p.Pfx) && p.Azure == null && string.IsNullOrEmpty(p.Command);

        private static string ProviderKind(SigningConfig p) =>
            !string.IsNullOrEmpty(p.Pfx) ? "pfx" : p.Azure != null ? "azure" : "command";

        /// <summary>
        /// Builds the build.ps1 signing pieces from relative (Source, Path, Mode) rows.
        /// <paramref name="package"/> is the MSI's key, or null when the MSI is not signed;
        /// <paramref name="packageInherits"/> says it is the files' key rather than its own;
        /// <paramref name="packageTimestampUrl"/> is signing.package.timestampUrl as written, so
        /// that an empty -PackageTimestampUrl follows -TimestampUrl at run time.
        /// </summary>
        internal static SigningScriptParts ComposeSigningScript(
            IReadOnlyList<(string Source, string Path, string Mode)> rows,
            SigningConfig files,
            SigningConfig? package,
            bool packageInherits = true,
            string? packageTimestampUrl = null)
        {
            var parts = new SigningScriptParts();
            var sb = new StringBuilder();
            if (rows.Count > 0)
            {
                sb.Append(PsSignFilesHeader);
                sb.Append("$signFiles = @(\n");
                foreach (var r in rows)
                    sb.Append($"    @{{ Source = {PsQuote(r.Source)}; Path = {PsQuote(r.Path)}; Mode = {PsQuote(r.Mode)} }}\n");
                sb.Append(")\n");
                sb.Append(PsCopyBlock);
            }

            bool filesHere   = rows.Count > 0 && ScriptSupports(files);
            bool packageHere = package != null && ScriptSupports(package);

            if (rows.Count > 0 && !filesHere)
            {
                string which = ProviderKind(files);
                Console.WriteLine($"Warning: signing.{which} is not supported by the exported build.ps1. It packages " +
                                  "unsigned files; sign them in your own pipeline.");
                sb.Append($"\nWrite-Host 'Packaged files are not signed here (signing.{which} is not supported by this script). " +
                          "Sign them before release.'\n");
            }
            if (package != null && !packageHere)
            {
                string which = (packageInherits ? "signing." : "signing.package.") + ProviderKind(package);
                Console.WriteLine($"Warning: {which} is not supported by the exported build.ps1. It builds an " +
                                  "unsigned MSI; sign it in your own pipeline.");
                sb.Append($"\nWrite-Host 'The MSI is not signed here ({which} is not supported by this script). " +
                          "Sign it before release.'\n");
            }
            if (!filesHere && !packageHere)
            {
                parts.PreBuild = sb.ToString();
                return parts;
            }

            parts.Params =
                ",\n    [switch]$SkipSigning" +
                $",\n    [string]$Thumbprint = {PsQuote(files.Thumbprint ?? string.Empty)}" +
                $",\n    [string]$TimestampUrl = {PsQuote(files.TimestampUrl ?? string.Empty)}" +
                $",\n    [string]$PackageThumbprint = {PsQuote(packageInherits ? string.Empty : package?.Thumbprint ?? string.Empty)}" +
                $",\n    [string]$PackageTimestampUrl = {PsQuote(packageTimestampUrl ?? string.Empty)}" +
                ",\n    [string]$SignTool = ''";

            sb.Append($"\n$signPackagedFiles = {(filesHere ? "$true" : "$false")}\n");
            sb.Append(PsSignSetup);
            if (filesHere)
                sb.Append(PsSignFilesBlock);
            parts.PreBuild = sb.ToString();
            parts.PostBuild = packageHere ? PsSignMsiBlock : PsSkipNoteBlock;
            return parts;
        }

        private const string PsSignFilesHeader = @"
# --- Packaged files to sign -------------------------------------------------
# Source is where AlliePack found the file; Path is what the WXS packages.
# Both are relative to this folder.  When they differ the file is copied first,
# so a rebuilt source is picked up.  Mode: always | ifUnsigned.
";

        private const string PsCopyBlock = @"
function Resolve-Here([string]$p) {
    if ([System.IO.Path]::IsPathRooted($p)) { return $p }
    return (Join-Path $scriptDir $p)
}

foreach ($f in $signFiles) {
    if ($f.Source -eq $f.Path) { continue }
    $src = Resolve-Here $f.Source
    $dst = Resolve-Here $f.Path
    if (Test-Path -LiteralPath $src) {
        try {
            New-Item -ItemType Directory -Force -Path (Split-Path $dst) -ErrorAction Stop | Out-Null
            Copy-Item -LiteralPath $src -Destination $dst -Force -ErrorAction Stop
            Set-ItemProperty -LiteralPath $dst -Name IsReadOnly -Value $false -ErrorAction Stop
        } catch {
            Write-Host ""Could not copy $($f.Source) to $($f.Path): $_""
            exit 1
        }
    } elseif (Test-Path -LiteralPath $dst) {
        Write-Host ""Warning: $($f.Source) not found; packaging the copy made at export time.""
    } else {
        Write-Host ""Missing: $($f.Source)""
        exit 1
    }
}
";

        private const string PsSignSetup = @"
function Find-SignTool {
    if ($SignTool) {
        if (Test-Path -LiteralPath $SignTool -PathType Leaf) { return $SignTool }
        Write-Host ""-SignTool not found: $SignTool""
        exit 1
    }
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($root in @(""${env:ProgramFiles(x86)}\Windows Kits\10\bin"", ""$env:ProgramFiles\Windows Kits\10\bin"")) {
        if (-not (Test-Path -LiteralPath $root)) { continue }
        foreach ($ver in (Get-ChildItem -LiteralPath $root -Directory | Sort-Object Name -Descending)) {
            foreach ($arch in @('x64', 'x86')) {
                $c = Join-Path $ver.FullName ""$arch\signtool.exe""
                if (Test-Path -LiteralPath $c) { return $c }
            }
        }
    }
    return $null
}

# An embedded signature only, as AlliePack itself checks.  Get-AuthenticodeSignature
# also reports catalog signatures, which do not travel with a copied file.
function Test-EmbeddedSignature([string]$p) {
    try { [void][System.Security.Cryptography.X509Certificates.X509Certificate]::CreateFromSignedFile($p); return $true }
    catch { return $false }
}

# Stops at the first failure: on a hardware token every failed attempt can use
# up one of the token's password retries.
function Invoke-Sign([string[]]$files) {
    $global:LASTEXITCODE = 0
    try {
        & $signToolExe @signArgs @files
    } catch {
        Write-Host ""signtool could not be run ($signToolExe): $_""
        exit 1
    }
    if ($LASTEXITCODE -ne 0) {
        Write-Host ""signtool failed (exit $LASTEXITCODE). Stopped at the first failure.""
        exit $LASTEXITCODE
    }
}

if (-not $SkipSigning) {
    $signToolExe = Find-SignTool
    if (-not $signToolExe) {
        Write-Host 'signtool.exe not found. Install the Windows SDK, pass -SignTool, or pass -SkipSigning.'
        exit 1
    }
    # The files need -Thumbprint; so does the MSI unless -PackageThumbprint names its own.
    if (-not $Thumbprint -and ($signPackagedFiles -or -not $PackageThumbprint)) {
        $now = Get-Date
        $certs = @(Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert |
            Where-Object { $_.HasPrivateKey -and $_.NotBefore -le $now -and $_.NotAfter -ge $now })
        if ($certs.Count -ne 1) {
            Write-Host ""No -Thumbprint given, and CurrentUser\My has $($certs.Count) usable code-signing certificates. Pass -Thumbprint:""
            foreach ($c in $certs) { Write-Host ""  $($c.Thumbprint)  $($c.Subject)"" }
            exit 1
        }
        $Thumbprint = $certs[0].Thumbprint
        Write-Host ""Certificate: $($certs[0].Subject) ($Thumbprint)""
    }
    function New-SignArgs([string]$tp, [string]$ts) {
        $a = @('sign', '/sha1', $tp, '/fd', 'sha256')
        if ($ts) { $a += @('/tr', $ts, '/td', 'sha256') }
        return $a
    }
    $signArgs = New-SignArgs $Thumbprint $TimestampUrl
}
";

        private const string PsSignFilesBlock = @"
if (-not $SkipSigning) {
    $toSign = @()
    foreach ($f in $signFiles) {
        $p = Resolve-Here $f.Path
        if ($f.Mode -eq 'ifUnsigned' -and (Test-EmbeddedSignature $p)) {
            Write-Host ""Already signed: $($f.Path)""
            continue
        }
        $toSign += $p
    }
    if ($toSign.Count -gt 0) {
        # The first file alone, so a wrong password or certificate fails on one file;
        # then the rest in batches that keep the command line under its limit.
        Invoke-Sign @($toSign[0])
        $batch = @()
        $len = 0
        foreach ($p in ($toSign | Select-Object -Skip 1)) {
            if ($batch.Count -gt 0 -and ($len + $p.Length + 3) -gt 30000) {
                Invoke-Sign $batch
                $batch = @()
                $len = 0
            }
            $batch += $p
            $len += $p.Length + 3
        }
        if ($batch.Count -gt 0) { Invoke-Sign $batch }
        Write-Host ""Signed $($toSign.Count) packaged file(s).""
    }
}
";

        private const string PsSignMsiBlock = @"
if (-not $SkipSigning) {
    $pkgTp = $Thumbprint
    if ($PackageThumbprint) { $pkgTp = $PackageThumbprint }
    $pkgTs = $TimestampUrl
    if ($PackageTimestampUrl) { $pkgTs = $PackageTimestampUrl }
    $signArgs = New-SignArgs $pkgTp $pkgTs
    Invoke-Sign @($msiPath)
    Write-Host ""Signed: $msiPath""
} else {
    Write-Host 'Signing skipped (-SkipSigning). Sign the packaged files and the MSI before release.'
}
";

        private const string PsSkipNoteBlock = @"
if ($SkipSigning) {
    Write-Host 'Signing skipped (-SkipSigning). Sign the packaged files before release.'
}
";

        internal static void WriteBuildScript(string exportDir, string safeName, List<string> extensions, string arch, string? eulaId,
                                              SigningScriptParts? signing = null)
        {
            signing ??= new SigningScriptParts();
            // Rules (global CLAUDE.md): set UTF-8 mode for any script that outputs text.
            // IMPORTANT: param() must be the very first statement in a PowerShell script.
            // Use {{ / }} to escape braces inside a C# interpolated verbatim string.

            // Extensions are resolved at BUILD time against whatever WiX toolset the
            // CLIENT has installed -- not shipped as version-locked DLLs.  WiX refuses to
            // load an extension whose version differs from the toolset, so the script reads
            // `wix --version` and adds each extension at that exact version to the global
            // cache, then references it by package id.  This decouples the artifact from
            // AlliePack's own WiX version (v5 here) so the client can build with v7.
            // -sw1044: suppress ambiguous short name; -sw5437: suppress legacy directory advisory.
            string extArrayItems = string.Join(", ", extensions.Select(p => $"'{p}'"));
            string extBuildFlags = extensions.Count > 0
                ? " " + string.Join(" ", extensions.Select(p => $"-ext {p}"))
                : "";

            // Version detection is always emitted when the script needs it (extension
            // resolution and/or EULA acceptance).  'wix --version' is exempt from the
            // EULA gate, so it works even before acceptance.
            bool needsPrep = extensions.Count > 0 || !string.IsNullOrEmpty(eulaId);
            string prepBlock = needsPrep
                ? $@"
# Detect the installed toolset version.  'wix --version' prints e.g.
# '7.0.0+<commit>'; take the semver before the '+'.
$wixVer   = ((wix --version) -split '\+', 2)[0].Trim()
$wixMajor = [int]($wixVer -split '\.')[0]
"
                : "";

            // OSMF EULA acceptance -- emitted ONLY when the caller opted in via the
            // AcceptEula variable.  Guarded on the major version because the 'eula'
            // subcommand exists only on WiX 7+, so the script stays safe on v5/v6.
            // Never in the WXS: acceptance is a visible, explicit step in build.ps1.
            string eulaBlock = "";
            if (!string.IsNullOrEmpty(eulaId))
            {
                // "auto" accepts whatever major the client's toolset reports; any other
                // value is treated as the literal EULA id (e.g. wix7).
                string idExpr = eulaId!.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    ? "wix$wixMajor"
                    : eulaId!;
                eulaBlock = $@"
# WiX v7+ blocks every command until the OSMF Maintenance Fee EULA is accepted
# (WIX7015).  Emitted because AcceptEula was set when this artifact was exported.
if ($wixMajor -ge 7) {{
    Write-Host ""Accepting WiX OSMF EULA: {idExpr}""
    wix eula accept ""{idExpr}""
    if ($LASTEXITCODE -ne 0) {{
        Write-Host ""wix eula accept failed (exit $LASTEXITCODE)""
        exit $LASTEXITCODE
    }}
}}
";
            }

            string extAddBlock = extensions.Count > 0
                ? $@"
# Resolve extensions against the installed toolset version.  WiX refuses to load
# version-mismatched extensions, so add each at the toolset version.
$extensions = @({extArrayItems})
foreach ($ext in $extensions) {{
    Write-Host ""Adding extension: $ext/$wixVer""
    wix extension add -g ""$ext/$wixVer""
    if ($LASTEXITCODE -ne 0) {{
        Write-Host ""wix extension add failed for $ext/$wixVer (exit $LASTEXITCODE)""
        exit $LASTEXITCODE
    }}
}}
"
                : "";

            string script =
$@"# ------------------------------------------------------------------------------
# AUTO-GENERATED by AlliePack -- do not edit by hand.
# This file is regenerated each time AlliePack exports a WXS artifact; any
# manual changes will be overwritten.
# https://github.com/seraphire/AlliePack
# ------------------------------------------------------------------------------
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$OutputPath = ''{signing.Params}
)

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$OutputEncoding           = [System.Text.Encoding]::UTF8
chcp 65001 | Out-Null

$scriptDir = $PSScriptRoot
$wxsFile   = Join-Path $scriptDir '{safeName}.wxs'

if (-not (Get-Command wix.exe -ErrorAction SilentlyContinue)) {{
    Write-Host 'wix.exe not found on PATH.'
    Write-Host 'Install WiX: dotnet tool install --global wix'
    exit 1
}}

if (-not $OutputPath) {{ $OutputPath = $scriptDir }}
{prepBlock}{eulaBlock}{extAddBlock}{signing.PreBuild}
$msiName = '{safeName}-' + $Version + '.msi'
$msiPath = Join-Path $OutputPath $msiName

Write-Host ""Building: $msiPath""

# Source paths in the WXS are relative to the export directory -- run wix from there.
Push-Location $scriptDir
try {{
    wix build $wxsFile -arch {arch} -d Version=$Version{extBuildFlags} -sw1044 -sw5437 -o $msiPath
    if ($LASTEXITCODE -ne 0) {{
        Write-Host ""wix build failed (exit $LASTEXITCODE)""
        exit $LASTEXITCODE
    }}
}} finally {{
    Pop-Location
}}
{signing.PostBuild}
Write-Host ""Done: $msiPath""
";
            System.IO.File.WriteAllText(
                Path.Combine(exportDir, "build.ps1"),
                script,
                System.Text.Encoding.UTF8);
        }

        private string ResolveEnvScope(EnvVarConfig ev, string rawInstallScope, bool isMachine)
        {
            if (ev.Scope != null)
                return ev.Scope.Resolve(_activeFlags);
            return isMachine ? "machine" : "user";
        }

        private ServiceInstaller BuildServiceInstaller(ServiceConfig svc)
        {
            var si = new ServiceInstaller
            {
                Name         = svc.Name,
                DisplayName  = svc.DisplayName ?? svc.Name,
                Description  = svc.Description ?? string.Empty,
                Account      = svc.Account,
                Start        = ParseSvcStartType(svc.Start),
                Type         = ParseSvcType(svc.Type),
                ErrorControl = ParseSvcErrorControl(svc.ErrorControl),
                StartOn      = svc.StartOnInstall ? SvcEvent.Install : null,
                StopOn       = SvcEvent.InstallUninstall_Wait,
                RemoveOn     = SvcEvent.Uninstall_Wait,
            };

            if (!string.IsNullOrEmpty(svc.Arguments))  si.Arguments          = svc.Arguments;
            if (!string.IsNullOrEmpty(svc.Password))   si.Password           = svc.Password;
            if (svc.Interactive.HasValue)               si.Interactive        = svc.Interactive;
            if (svc.DelayedAutoStart.HasValue)          si.DelayedAutoStart   = svc.DelayedAutoStart;

            if (svc.OnFailure != null)
            {
                si.FirstFailureActionType  = ParseFailureAction(svc.OnFailure.First);
                si.SecondFailureActionType = ParseFailureAction(svc.OnFailure.Second);
                si.ThirdFailureActionType  = ParseFailureAction(svc.OnFailure.Third);
                if (svc.OnFailure.ResetAfterDays.HasValue)
                    si.ResetPeriodInDays = svc.OnFailure.ResetAfterDays;
                if (svc.OnFailure.RestartDelaySeconds.HasValue)
                    si.RestartServiceDelayInSeconds = svc.OnFailure.RestartDelaySeconds;
            }

            if (svc.DependsOn.Any())
                si.DependsOn = svc.DependsOn.Select(d => new ServiceDependency(d)).ToArray();

            return si;
        }

        // Standard actions a deferred custom action may follow: they run inside the install script.
        static readonly HashSet<string> DeferredAnchors = new HashSet<string>(StringComparer.Ordinal)
        {
            "InstallInitialize", "ProcessComponents", "UnpublishFeatures", "RemoveRegistryValues",
            "RemoveShortcuts", "RemoveFiles", "InstallFiles", "DuplicateFiles", "MoveFiles",
            "WriteRegistryValues", "WriteIniValues", "WriteEnvironmentStrings", "RegisterUser",
            "RegisterProduct", "CreateShortcuts", "RegisterClassInfo", "RegisterExtensionInfo",
            "RegisterProgIdInfo", "PublishFeatures", "PublishProduct", "InstallServices", "StartServices",
        };

        internal static void ValidateCustomActions(List<CustomActionConfig> actions)
        {
            foreach (var ca in actions)
            {
                string label = $"customActions '{ca.File}'";
                if (string.IsNullOrWhiteSpace(ca.File))
                    throw new InvalidOperationException("customActions: file: is required.");
                if (!DeferredAnchors.Contains(ca.After))
                    throw new InvalidOperationException(
                        $"{label}: after: '{ca.After}' is not a standard action between InstallInitialize and InstallFinalize " +
                        $"(one of {string.Join(", ", DeferredAnchors)}).");
                if (!string.Equals(ca.OnError, "fail", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(ca.OnError, "ignore", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{label}: onError: must be fail or ignore, not '{ca.OnError}'.");
                if (!IsWhenRemoved(ca) && !string.Equals(ca.When, "installed", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{label}: when: must be installed or removed, not '{ca.When}'.");
                if (IsWhenRemoved(ca) && !string.IsNullOrWhiteSpace(ca.Condition))
                    throw new InvalidOperationException($"{label}: use when: removed or condition:, not both.");
                if (IsWhenRemoved(ca) && !BeforeRemoveFiles.Contains(ca.After))
                    throw new InvalidOperationException(
                        $"{label}: when: removed needs an after: that precedes RemoveFiles, where the program is deleted " +
                        $"(one of {string.Join(", ", BeforeRemoveFiles)}), not '{ca.After}'.");
            }
        }

        static readonly HashSet<string> BeforeRemoveFiles = new HashSet<string>(StringComparer.Ordinal)
        {
            "InstallInitialize", "ProcessComponents", "UnpublishFeatures", "RemoveRegistryValues", "RemoveShortcuts",
        };

        static bool IsWhenRemoved(CustomActionConfig ca) =>
            string.Equals(ca.When, "removed", StringComparison.OrdinalIgnoreCase);

        internal static void ValidateOnlyIf(List<FeatureConfig> features, bool customUi)
        {
            foreach (var fc in features.Where(f => f.OnlyIf != null))
            {
                string label = $"Feature '{fc.Id}' onlyIf";
                string file = fc.OnlyIf!.File;
                if (string.IsNullOrWhiteSpace(file))
                    throw new InvalidOperationException($"{label}: file: is required.");
                if (file.IndexOfAny(new[] { '*', '?' }) >= 0)
                    throw new InvalidOperationException($"{label}: file: '{file}' must not contain wildcards.");
                bool rooted = (file.StartsWith("[") && file.IndexOf(']') > 1)
                    || (file.Length > 3 && char.IsLetter(file[0]) && file[1] == ':' && (file[2] == '\\' || file[2] == '/'));
                if (!rooted || InstallerExtras.SplitSearchPath(file).Name.Length == 0)
                    throw new InvalidOperationException(
                        $"{label}: file: '{file}' must be a full path to a file, starting with a folder property such as [AppDataFolder] or a drive.");
                if (file.StartsWith("[INSTALLDIR]", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"{label}: file: cannot use [INSTALLDIR]; the search runs before the install folder is known.");
                if (customUi)
                    throw new InvalidOperationException($"{label}: needs ui.type: standard.");
            }
        }

        // Duplicate destinations are checked in InstallerExtras.Apply, against the resolved
        // directory of each anchor file; the anchor paths here cannot show that two different
        // files share a directory.
        internal static void ValidateCopyFiles(List<CopyFileConfig> copies)
        {
            foreach (var cf in copies)
            {
                string label = $"copyFiles '{cf.DestinationName}'";
                if (string.IsNullOrWhiteSpace(cf.File))
                    throw new InvalidOperationException($"{label}: file: is required.");
                foreach (var (field, value) in new[] { ("sourceName", cf.SourceName), ("destinationName", cf.DestinationName) })
                {
                    if (string.IsNullOrWhiteSpace(value))
                        throw new InvalidOperationException($"{label}: {field}: is required.");
                    if (value.IndexOfAny(new[] { '\\', '/' }) >= 0)
                        throw new InvalidOperationException($"{label}: {field}: '{value}' must be a file name, not a path.");
                }
                if (string.Equals(cf.SourceName, cf.DestinationName, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"{label}: sourceName and destinationName must differ.");
            }
        }

        internal static void ValidateFileAssociations(List<FileAssociationConfig> associations)
        {
            var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var progIds    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var fa in associations)
            {
                if (string.IsNullOrWhiteSpace(fa.Extension) || fa.Extension.StartsWith("."))
                    throw new InvalidOperationException(
                        $"fileAssociations: extension '{fa.Extension}' must be given without the leading dot.");
                if (string.IsNullOrWhiteSpace(fa.File))
                    throw new InvalidOperationException(
                        $"fileAssociations '{fa.Extension}': file: is required.");
                if (!extensions.Add(fa.Extension))
                    throw new InvalidOperationException(
                        $"fileAssociations: extension '{fa.Extension}' is declared more than once.");
                string progId = string.IsNullOrEmpty(fa.ProgId) ? fa.Extension : fa.ProgId!;
                if (!progIds.Add(progId))
                    throw new InvalidOperationException(
                        $"fileAssociations: progId '{progId}' is declared more than once.");
            }
        }

        static readonly HashSet<string> RegistryRoots =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "HKLM", "HKCU", "HKCR", "HKU" };

        internal static void ValidateRequirements(List<RequirementConfig> requirements)
        {
            foreach (var req in requirements)
            {
                if (string.IsNullOrWhiteSpace(req.Name))
                    throw new InvalidOperationException("requires: every entry needs a name:.");
                string label = $"requires '{req.Name}'";
                if (string.IsNullOrWhiteSpace(req.Registry.Key))
                    throw new InvalidOperationException($"{label}: registry.key is required.");
                if (!RegistryRoots.Contains(req.Registry.Root))
                    throw new InvalidOperationException(
                        $"{label}: registry.root '{req.Registry.Root}' must be HKLM, HKCU, HKCR or HKU.");
                if (req.Registry.Bitness is int bits && bits != 32 && bits != 64)
                    throw new InvalidOperationException(
                        $"{label}: registry.bitness must be 32 or 64 (or omitted), not {bits}.");
                if (req.File != null && (req.File.Length == 0 || req.File.IndexOfAny(new[] { '\\', '/' }) >= 0))
                    throw new InvalidOperationException(
                        $"{label}: file: must be a bare file name in the directory the registry value names.");
            }
        }

        private void AttachShortcut(
            ShortcutInfo s,
            string installPath,
            bool isMachine,
            Dictionary<string, Dir> shortcutRootDirs,
            List<WixEntity> entities,
            Dictionary<string, File> fileMap,
            string? featureLabel = null)
        {
            string targetPath = ResolvePath(s.Target, installPath);
            if (!fileMap.TryGetValue(targetPath, out var wixFile))
            {
                string label = featureLabel != null ? $"Feature '{featureLabel}' shortcut" : "Shortcut";
                Console.WriteLine($"Warning: {label} target not found: {s.Target} (Resolved to: {targetPath})");
                if (_options.Debug)
                {
                    Console.WriteLine($"  [debug] fileMap contains {fileMap.Count} entries:");
                    foreach (var key in fileMap.Keys)
                        Console.WriteLine($"  [debug]   {key}");
                }
                return;
            }

            string folder = ResolveFolder(s.Folder, isMachine);
            string? rootKey = null;
            if (folder.StartsWith("%"))
                rootKey = folder.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries)[0];
            else if (folder.StartsWith("[") && folder.Contains("]"))
                rootKey = folder.Substring(0, folder.IndexOf(']') + 1);

            if (rootKey != null)
            {
                if (!shortcutRootDirs.TryGetValue(rootKey, out var rootDirEntity))
                {
                    rootDirEntity = new Dir(rootKey);
                    shortcutRootDirs[rootKey] = rootDirEntity;
                    entities.Add(rootDirEntity);
                }

                Dir current = shortcutRootDirs[rootKey];
                string[] parts = folder.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 1; i < parts.Length; i++)
                {
                    var existing = current.Dirs.FirstOrDefault(d => d.Name == parts[i]);
                    if (existing == null)
                    {
                        existing = new Dir(parts[i]);
                        current.Dirs = (current.Dirs ?? new Dir[0]).Concat(new[] { existing }).ToArray();
                    }
                    current = existing;
                }
            }

            // WiX rejects Description="" (WIX0006), so leave it unset when not given.
            var shortcut = new FileShortcut(s.Name, folder);
            if (!string.IsNullOrEmpty(s.Description))
                shortcut.Description = s.Description;
            if (!string.IsNullOrEmpty(s.Icon))
                shortcut.IconFile = _resolver.Resolve(s.Icon!);
            wixFile.Shortcuts = (wixFile.Shortcuts ?? new FileShortcut[0]).Concat(new[] { shortcut }).ToArray();
        }

        internal Dir? BuildGroupDir(
            FileGroupConfig group,
            string destPath,
            Dir? installDir,
            Feature? feature,
            string? featureLabel = null)
        {
            string groupLabel = featureLabel != null
                ? $"Feature '{featureLabel}' group '{group.Id}'"
                : $"Group '{group.Id}'";

            var groupFiles = new List<File>();
            foreach (var item in group.Files)
            {
                var resolved = _resolver.ResolveGlob(item.Source);
                if (!resolved.Any())
                {
                    Console.WriteLine($"Warning: {groupLabel}: no files matched '{item.Source}'");
                    continue;
                }
                bool neverOverwrite = string.Equals(group.Condition, "notExists", StringComparison.OrdinalIgnoreCase);
                foreach (var filePath in resolved)
                {
                    var wf = new File(_signPlan?.Map(filePath) ?? filePath);
                    if (feature != null) wf.Feature = feature;
                    if (!string.IsNullOrEmpty(item.Rename)) wf.Name = item.Rename;
                    var attrs = new List<string>();
                    if (neverOverwrite) attrs.Add("Component:NeverOverwrite=yes");
                    if (group.Permanent) attrs.Add("Component:Permanent=yes");
                    if (attrs.Count > 0) wf.AttributesDefinition = string.Join(";", attrs);
                    groupFiles.Add(wf);
                }
            }

            if (!groupFiles.Any()) return null;

            string[] groupPathParts = destPath.Replace('/', '\\')
                .Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);

            // [INSTALLDIR] is not a standard WiX folder property -- it is the id of the
            // directory AlliePack builds from product.installDir.  Anchor the group onto
            // that existing Dir instead of emitting a second root, so group files land in
            // the install folder alongside structure: content.  Trailing segments create
            // (or reuse) subfolders under it: "[INSTALLDIR]\Help" -> INSTALLDIR\Help.
            if (groupPathParts.Length > 0 && IsInstallDirToken(groupPathParts[0]))
            {
                if (installDir == null)
                {
                    Console.WriteLine($"Warning: {groupLabel}: [INSTALLDIR] is not available as a destination");
                    return null;
                }

                Dir anchor = installDir;
                for (int i = 1; i < groupPathParts.Length; i++)
                    anchor = GetOrAddChildDir(anchor, groupPathParts[i]);

                anchor.Files = (anchor.Files ?? new File[0]).Concat(groupFiles).ToArray();

                if (_options.IsVerbose)
                    Console.WriteLine($"{groupLabel}: {groupFiles.Count} file(s) -> {destPath}");

                // Attached in place; there is no new root directory for the caller to add.
                return null;
            }

            Dir groupRootDir = new Dir(groupPathParts[0]);
            Dir leafDir = groupRootDir;
            for (int i = 1; i < groupPathParts.Length; i++)
            {
                var next = new Dir(groupPathParts[i]);
                leafDir.Dirs = new[] { next };
                leafDir = next;
            }
            leafDir.Files = groupFiles.ToArray();

            if (_options.IsVerbose)
                Console.WriteLine($"{groupLabel}: {groupFiles.Count} file(s) -> {destPath}");

            return groupRootDir;
        }

        /// <summary>
        /// Resolves a group's <c>destinationDir</c> to a directory path.  A bracketed
        /// value is a WiX path written inline (<c>[INSTALLDIR]</c>,
        /// <c>[INSTALLDIR]\Help</c>, <c>[CommonAppDataFolder]\Acme</c>) and is used as
        /// written; anything else is an id that must appear in <c>directories:</c>.
        /// </summary>
        internal static bool TryResolveGroupDestination(
            string destinationDir,
            Dictionary<string, string> namedDirMap,
            out string destPath)
        {
            destPath = string.Empty;
            if (string.IsNullOrWhiteSpace(destinationDir)) return false;

            string trimmed = destinationDir.Trim();
            if (trimmed.StartsWith("["))
            {
                destPath = trimmed;
                return true;
            }

            return namedDirMap.TryGetValue(trimmed, out destPath!);
        }

        /// <summary>
        /// True when a resolved group destination lands inside the install directory,
        /// i.e. its first path segment is [INSTALLDIR].
        /// </summary>
        internal static bool IsInstallDirDestination(string destPath)
        {
            if (string.IsNullOrWhiteSpace(destPath)) return false;
            string[] parts = destPath.Replace('/', '\\')
                .Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 0 && IsInstallDirToken(parts[0]);
        }

        /// <summary>
        /// True when a path segment names the install directory itself.
        /// </summary>
        internal static bool IsInstallDirToken(string segment)
        {
            return string.Equals(segment, "[INSTALLDIR]", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns the child directory of <paramref name="parent"/> with the given name,
        /// creating it when absent.  Reusing an existing child keeps a group that targets
        /// an INSTALLDIR subfolder in the same WiX directory as the structure: content
        /// already there, rather than producing a duplicate directory element.
        /// </summary>
        internal static Dir GetOrAddChildDir(Dir parent, string name)
        {
            var existing = parent.Dirs?.FirstOrDefault(
                d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;

            var child = new Dir(name);
            parent.Dirs = (parent.Dirs ?? new Dir[0]).Concat(new[] { child }).ToArray();
            return child;
        }

        internal List<ResolvedFile> DeduplicateFiles(List<ResolvedFile> files)
        {
            var dict = new Dictionary<string, ResolvedFile>(StringComparer.OrdinalIgnoreCase);
            int duplicateCount = 0;

            foreach (var file in files)
            {
                string key = file.RelativeDestinationPath.Replace('/', '\\').TrimStart('\\');
                if (dict.TryGetValue(key, out var existing))
                {
                    // Check if they are the same file
                    if (IsSameFile(file.SourcePath, existing.SourcePath))
                    {
                        existing.DuplicateSignModes.Add(file.SignMode);
                        existing.DuplicateSignModes.AddRange(file.DuplicateSignModes);
                        existing.MergeFeaturesFrom(file);
                        duplicateCount++;
                        continue; 
                    }
                    
                    // If they are different, we'll take the one from the most recent project (last one in the list)
                    // or maybe we should keep both? No, they go to the same destination.
                    // We'll replace and log it if verbose.
                    if (_options.IsVerbose)
                    {
                        Console.WriteLine($"Warning: Different files found for '{key}'. Keeping '{file.SourcePath}'.");
                    }
                    dict[key] = file;
                }
                else
                {
                    dict[key] = file;
                }
            }

            if (duplicateCount > 0)
            {
                Console.WriteLine($"Removed {duplicateCount} duplicate files.");
            }

            return dict.Values.ToList();
        }

        private bool IsSameFile(string path1, string path2)
        {
            if (path1.Equals(path2, StringComparison.OrdinalIgnoreCase)) return true;

            var fi1 = new FileInfo(path1);
            var fi2 = new FileInfo(path2);

            if (!fi1.Exists || !fi2.Exists) return false;
            if (fi1.Length != fi2.Length) return false;

            using var sha = SHA256.Create();
            using var s1 = System.IO.File.OpenRead(path1);
            using var s2 = System.IO.File.OpenRead(path2);
            var h1 = sha.ComputeHash(s1);
            sha.Initialize();
            var h2 = sha.ComputeHash(s2);
            return h1.SequenceEqual(h2);
        }

        /// <summary>
        /// Applies the element's onEmpty policy after a source/project/solution resolves to
        /// zero files.  warn (default) prints a message; error throws; ignore is silent.
        /// </summary>
        private void ApplyOnEmptyPolicy(StructureElement element, string label)
        {
            switch (element.OnEmpty.ToLowerInvariant())
            {
                case "ignore":
                    return;
                case "error":
                    throw new InvalidOperationException(
                        $"No files matched for {label}. " +
                        $"Set onEmpty: warn or onEmpty: ignore to suppress this error.");
                default: // "warn" and anything unrecognised
                    if (!element.OnEmpty.Equals("warn", StringComparison.OrdinalIgnoreCase))
                        Console.WriteLine($"Warning: Unknown onEmpty value '{element.OnEmpty}'; treating as 'warn'.");
                    Console.WriteLine($"Warning: No files matched for {label}.");
                    break;
            }
        }

        private List<ResolvedFile> ProcessElement(StructureElement element, string currentPath = "",
                                                  FileSignMode? inheritedSign = null)
        {
            var result = new List<ResolvedFile>();

            // sign: is inherited by contents:; the nearest setting wins.
            FileSignMode? sign = string.IsNullOrWhiteSpace(element.Sign)
                ? inheritedSign
                : SigningHelper.ParseFileMode(element.Sign!, $"sign: on {DescribeElement(element)}");
            
            string newPath = currentPath;
            if (!string.IsNullOrEmpty(element.FolderName))
            {
                if (element.FolderName!.StartsWith("["))
                    newPath = element.FolderName;
                else
                    newPath = Path.Combine(currentPath, element.FolderName);
            }

            if (element.Contents != null)
            {
                foreach (var child in element.Contents)
                {
                    result.AddRange(ProcessElement(child, newPath, sign));
                }
            }

            int ownStart = result.Count;

            if (!string.IsNullOrEmpty(element.Source))
            {
                if (_options.Debug)
                {
                    string resolvedSource = _resolver.Resolve(element.Source!);
                    Console.WriteLine($"  [debug] source: {element.Source}");
                    Console.WriteLine($"  [debug]      -> {resolvedSource}");
                }

                var filesWithPaths = _resolver.ResolveGlobWithPaths(element.Source ?? "");

                // Exclusions
                if (element.ExcludeFiles.Count > 0)
                {
                    var matcher = new Matcher();
                    matcher.AddInclude("**/*");
                    foreach (var exc in element.ExcludeFiles) matcher.AddExclude(exc);

                    filesWithPaths = filesWithPaths.Where(t => {
                        string? dir = Path.GetDirectoryName(t.AbsolutePath);
                        if (dir == null) return true;
                        var res = matcher.Execute(new Microsoft.Extensions.FileSystemGlobbing.Abstractions.DirectoryInfoWrapper(new DirectoryInfo(dir)));
                        return res.Files.Any(m => Path.Combine(dir, m.Path).Equals(t.AbsolutePath, StringComparison.OrdinalIgnoreCase));
                    }).ToList();
                }

                if (filesWithPaths.Count == 0)
                {
                    if (!string.IsNullOrEmpty(element.Source) && !element.Source!.Contains("*") && !element.Source.Contains("?"))
                    {
                        // Non-glob single file reference — add directly (may not exist yet).
                        string sourcePath = _resolver.Resolve(element.Source);
                        Debug($"  source file: {sourcePath}");
                        result.Add(new ResolvedFile {
                            SourcePath = sourcePath,
                            RelativeDestinationPath = Path.Combine(newPath, Path.GetFileName(sourcePath))
                        });
                    }
                    else
                    {
                        Debug($"  source matched 0 files (glob returned nothing)");
                        ApplyOnEmptyPolicy(element, $"source: {element.Source}");
                    }
                }
                else
                {
                    Debug($"  source matched {filesWithPaths.Count} file(s):");
                    foreach (var (absPath, relPath) in filesWithPaths)
                    {
                        Debug($"    {absPath}");
                        result.Add(new ResolvedFile {
                            SourcePath = absPath,
                            RelativeDestinationPath = string.IsNullOrEmpty(newPath)
                                ? relPath
                                : newPath + "\\" + relPath
                        });
                    }
                }
            }
            else if (!string.IsNullOrEmpty(element.Solution))
            {
                string configuration = _resolver.Tokens.Substitute(element.Configuration);
                string platform      = _resolver.Tokens.Substitute(element.Platform);

                if (_options.Debug)
                {
                    string resolvedSln = _resolver.Resolve(element.Solution!);
                    Console.WriteLine($"  [debug] solution:        {element.Solution}");
                    Console.WriteLine($"  [debug]              ->  {resolvedSln}");
                    Console.WriteLine($"  [debug]   configuration: {configuration}");
                    Console.WriteLine($"  [debug]   platform:      {platform}");
                    if (element.IncludeProjects.Any())
                        Console.WriteLine($"  [debug]   includeProjects: {string.Join(", ", element.IncludeProjects)}");
                    if (element.ExcludeProjects.Any())
                        Console.WriteLine($"  [debug]   excludeProjects: {string.Join(", ", element.ExcludeProjects)}");
                    if (element.ExcludeFiles.Any())
                        Console.WriteLine($"  [debug]   excludeFiles:    {string.Join(", ", element.ExcludeFiles)}");
                }

                var solFiles = _solutionResolver.ResolveSolution(element.Solution ?? "", configuration, platform, element.IncludeProjects, element.ExcludeProjects, element.ExcludeFiles);
                foreach (var f in solFiles)
                    f.RelativeDestinationPath = Path.Combine(newPath, f.RelativeDestinationPath);

                Debug($"  solution matched {solFiles.Count} file(s):");
                foreach (var f in solFiles) Debug($"    {f.SourcePath}");

                if (solFiles.Count == 0)
                    ApplyOnEmptyPolicy(element, $"solution: {element.Solution}");

                result.AddRange(solFiles);
            }
            else if (!string.IsNullOrEmpty(element.Project))
            {
                string configuration = _resolver.Tokens.Substitute(element.Configuration);
                string platform      = _resolver.Tokens.Substitute(element.Platform);

                if (_options.Debug)
                {
                    string resolvedProj = _resolver.Resolve(element.Project!);
                    Console.WriteLine($"  [debug] project:         {element.Project}");
                    Console.WriteLine($"  [debug]              ->  {resolvedProj}");
                    Console.WriteLine($"  [debug]   configuration: {configuration}");
                    Console.WriteLine($"  [debug]   platform:      {platform}");
                    if (element.ExcludeFiles.Any())
                        Console.WriteLine($"  [debug]   excludeFiles:    {string.Join(", ", element.ExcludeFiles)}");
                }

                var projFiles = _solutionResolver.ResolveProject(element.Project ?? "", configuration, platform, element.ExcludeFiles);
                foreach (var f in projFiles)
                    f.RelativeDestinationPath = Path.Combine(newPath, f.RelativeDestinationPath);

                Debug($"  project matched {projFiles.Count} file(s):");
                foreach (var f in projFiles) Debug($"    {f.SourcePath}");

                if (projFiles.Count == 0)
                    ApplyOnEmptyPolicy(element, $"project: {element.Project}");

                result.AddRange(projFiles);
            }

            // Contents already carry their own (inherited) setting.
            for (int i = ownStart; i < result.Count; i++)
                result[i].SignMode = sign;

            return result;
        }

        private static string DescribeElement(StructureElement e) =>
            e.Source   != null ? $"source '{e.Source}'" :
            e.Project  != null ? $"project '{e.Project}'" :
            e.Solution != null ? $"solution '{e.Solution}'" :
            e.FolderName != null ? $"folder '{e.FolderName}'" : "a structure entry";

        private (List<WixEntity> entities, Dictionary<string, File> fileMap) ConvertResolvedFilesToEntities(List<ResolvedFile> files, string installPath)
        {
            var rootDirs = new List<Dir>();
            var rootFiles = new List<File>();
            var fileMap = new Dictionary<string, File>(StringComparer.OrdinalIgnoreCase);
            var seenNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            seenNames[""] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                string relPath = file.RelativeDestinationPath;
                string fullDestPath = Path.Combine(installPath, relPath);
                string[] parts = relPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                
                if (parts.Length == 1)
                {
                    var wixFile = new File(file.SourcePath);
                    AssignFeatures(wixFile, file);
                    string fileName = Path.GetFileName(file.SourcePath);
                    string? sfn = GenerateShortName(fileName, seenNames[""]);
                    if (sfn != null)
                    {
                        wixFile.AttributesDefinition = $"ShortName={sfn}";
                        seenNames[""].Add(sfn);
                    }
                    rootFiles.Add(wixFile);
                    fileMap[fullDestPath] = wixFile;
                }
                else
                {
                    // Navigate/Create Dir structure
                    string currentPath = parts[0];
                    Dir current = GetOrCreateDir(rootDirs, parts[0], seenNames[""]);

                    for (int i = 1; i < parts.Length - 1; i++)
                    {
                        string parentPath = currentPath;
                        currentPath = Path.Combine(currentPath, parts[i]);
                        if (!seenNames.ContainsKey(parentPath)) seenNames[parentPath] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        current = GetOrCreateDir(current, parts[i], seenNames[parentPath]);
                    }

                    if (!seenNames.ContainsKey(currentPath)) seenNames[currentPath] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var wixFile = new File(file.SourcePath);
                    AssignFeatures(wixFile, file);
                    string fileName = Path.GetFileName(file.SourcePath);
                    string? sfn = GenerateShortName(fileName, seenNames[currentPath]);
                    if (sfn != null)
                    {
                        wixFile.AttributesDefinition = $"ShortName={sfn}";
                        seenNames[currentPath].Add(sfn);
                    }

                    current.Files = (current.Files ?? new File[0]).Concat(new[] { wixFile }).ToArray();
                    fileMap[fullDestPath] = wixFile;
                }
            }

            var entities = new List<WixEntity>();
            entities.AddRange(rootDirs);
            entities.AddRange(rootFiles);
            return (entities, fileMap);
        }

        /// <summary>
        /// One feature keeps the single-feature form, so existing output is unchanged;
        /// several give one component with a ComponentRef in each feature.  No feature
        /// leaves the file in WixSharp's default (Complete) feature.
        /// </summary>
        internal static void AssignFeatures(File wixFile, ResolvedFile file)
        {
            if (file.WixFeature == null) return;
            if (file.ExtraFeatures.Count == 0)
                wixFile.Feature = file.WixFeature;
            else
                wixFile.Features = new[] { file.WixFeature }.Concat(file.ExtraFeatures).ToArray();
        }

        private Dir GetOrCreateDir(List<Dir> list, string name, HashSet<string> seen)
        {
            var existing = list.FirstOrDefault(d => d.Name == name);
            if (existing != null) return existing;
            
            var @new = new Dir(name);
            if (!name.StartsWith("[") || !name.EndsWith("]"))
            {
                string? sfn = GenerateShortName(name, seen);
                if (sfn != null)
                {
                    @new.AttributesDefinition = $"ShortName={sfn}";
                    seen.Add(sfn);
                }
            }
            list.Add(@new);
            return @new;
        }

        private Dir GetOrCreateDir(Dir parent, string name, HashSet<string> seen)
        {
            var existing = (parent.Dirs ?? new Dir[0]).FirstOrDefault(d => d.Name == name);
            if (existing != null) return existing;
            
            var @new = new Dir(name);
            if (!name.StartsWith("[") || !name.EndsWith("]"))
            {
                string? sfn = GenerateShortName(name, seen);
                if (sfn != null)
                {
                    @new.AttributesDefinition = $"ShortName={sfn}";
                    seen.Add(sfn);
                }
            }
            parent.Dirs = (parent.Dirs ?? new Dir[0]).Concat(new[] { @new }).ToArray();
            return @new;
        }

        private string? GenerateShortName(string longName, HashSet<string> seen)
        {
            string name = Path.GetFileNameWithoutExtension(longName);
            string ext = Path.GetExtension(longName).TrimStart('.');

            // Clean name and ext (only alnum allowed for SFN)
            name = new string(name.Where(char.IsLetterOrDigit).ToArray());
            ext = new string(ext.Where(char.IsLetterOrDigit).ToArray());
            if (ext.Length > 3) ext = ext.Substring(0, 3);

            if (string.IsNullOrEmpty(name)) name = "FILE";

            // If it can be 8.3 natively and isn't seen yet, return it in upper case
            int dotIdx = longName.IndexOf('.');
            string originalBase = dotIdx >= 0 ? longName.Substring(0, dotIdx) : longName;
            string originalExt = dotIdx >= 0 ? longName.Substring(dotIdx + 1) : "";
            if (originalBase.Length <= 8 && originalExt.Length <= 3 && longName.Count(c => c == '.') <= 1 && !longName.Contains(" "))
            {
                // Already 8.3-compliant — no need to set ShortName, WiX handles it automatically
                return null;
            }

            int suffix = 1;
            while (true)
            {
                string suffixStr = "~" + suffix;
                int maxBase = 8 - suffixStr.Length;
                string basePart = name.Length > maxBase ? name.Substring(0, maxBase) : name;
                string candidate = basePart + suffixStr;
                if (!string.IsNullOrEmpty(ext)) candidate += "." + ext;
                
                candidate = candidate.ToUpper();
                if (!seen.Contains(candidate)) return candidate;
                
                suffix++;
                if (suffix > 9999) return null; // Let Wix handle if we have too many collisions
            }
        }

        // -----------------------------------------------------------------------
        // Feature helpers
        // -----------------------------------------------------------------------

        private static FeatureDisplay ParseFeatureDisplay(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "expand":  return FeatureDisplay.expand;
                case "hidden":  return FeatureDisplay.hidden;
                default:        return FeatureDisplay.collapse;
            }
        }

        // -----------------------------------------------------------------------
        // Service helpers
        // -----------------------------------------------------------------------

        private static SvcStartType ParseSvcStartType(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "auto":     return SvcStartType.auto;
                // WiX/SCM canonical name is "demand"; "manual" accepted as a common alias.
                case "demand":
                case "manual":   return SvcStartType.demand;
                case "disabled": return SvcStartType.disabled;
                case "boot":     return SvcStartType.boot;
                case "system":   return SvcStartType.system;
                default:
                    Console.WriteLine($"Warning: Unknown service start type '{s}'. Valid values: auto, demand, disabled, boot, system.");
                    return SvcStartType.auto;
            }
        }

        private static SvcType ParseSvcType(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "ownprocess":
                case "own":      return SvcType.ownProcess;
                case "shareprocess":
                case "share":    return SvcType.shareProcess;
                default:
                    Console.WriteLine($"Warning: Unknown service type '{s}', using 'ownProcess'");
                    return SvcType.ownProcess;
            }
        }

        private static SvcErrorControl ParseSvcErrorControl(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "ignore":   return SvcErrorControl.ignore;
                case "normal":   return SvcErrorControl.normal;
                case "critical": return SvcErrorControl.critical;
                default:
                    Console.WriteLine($"Warning: Unknown service errorControl '{s}', using 'normal'");
                    return SvcErrorControl.normal;
            }
        }

        private static FailureActionType ParseFailureAction(string s)
        {
            switch (s.ToLowerInvariant())
            {
                case "none":       return FailureActionType.none;
                case "restart":    return FailureActionType.restart;
                case "reboot":     return FailureActionType.reboot;
                case "runcommand":
                case "run":        return FailureActionType.runCommand;
                default:
                    Console.WriteLine($"Warning: Unknown failure action '{s}', using 'none'");
                    return FailureActionType.none;
            }
        }

        // -----------------------------------------------------------------------
        // Registry helpers
        // -----------------------------------------------------------------------

        private static RegistryHive ParseRegistryHive(string root)
        {
            switch (root.ToUpperInvariant())
            {
                case "HKLM":
                case "HKEY_LOCAL_MACHINE":
                case "LOCALMACHINE":
                    return RegistryHive.LocalMachine;
                case "HKCU":
                case "HKEY_CURRENT_USER":
                case "CURRENTUSER":
                    return RegistryHive.CurrentUser;
                case "HKCR":
                case "HKEY_CLASSES_ROOT":
                case "CLASSESROOT":
                    return RegistryHive.ClassesRoot;
                case "HKU":
                case "HKEY_USERS":
                case "USERS":
                    return RegistryHive.Users;
                default:
                    Console.WriteLine($"Warning: Unknown registry hive '{root}', defaulting to HKLM");
                    return RegistryHive.LocalMachine;
            }
        }

        /// <summary>
        /// Converts the YAML string value to the correct CLR type for WixSharp:
        /// dword -> int, qword -> long, everything else -> string.
        /// </summary>
        private static object ParseRegistryValueData(string value, string type)
        {
            switch (type.ToLowerInvariant())
            {
                case "dword":
                    // Accept decimal or 0x hex
                    if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        return Convert.ToInt32(value.Substring(2), 16);
                    if (int.TryParse(value, out int i))
                        return i;
                    Console.WriteLine($"Warning: dword value '{value}' could not be parsed, using 0");
                    return 0;

                case "qword":
                    if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                        return Convert.ToInt64(value.Substring(2), 16);
                    if (long.TryParse(value, out long l))
                        return l;
                    Console.WriteLine($"Warning: qword value '{value}' could not be parsed, using 0");
                    return 0L;

                default:
                    // string, expandString, multiString, binary -- pass as string;
                    // WixSharp Type property handles the distinction.
                    return value;
            }
        }

        /// <summary>
        /// Returns the WixSharp Type string to set on a RegValue, or null when
        /// WixSharp can infer the correct type from the CLR value alone.
        /// </summary>
        private static string? MapRegistryTypeName(string yamlType)
        {
            switch (yamlType.ToLowerInvariant())
            {
                case "string":        return null;            // WixSharp infers "string" from string CLR type
                case "dword":         return null;            // WixSharp infers "integer" from int CLR type
                case "qword":         return "integer";       // WixSharp may not handle long; force "integer"
                case "expandstring":  return "expandable";
                case "multistring":   return "multiString";
                case "binary":        return "binary";
                default:              return null;
            }
        }

        // -----------------------------------------------------------------------
        // Scope helpers
        // -----------------------------------------------------------------------

        /// <summary>
        /// Validates and returns the install scope. Valid values are perMachine, perUser and
        /// perUserOrMachine. 'both' was removed in ADR-0004 -- use Flags to produce separate per-user and
        /// per-machine Packages from a single Package Definition instead.
        /// </summary>
        private static string ComputeEffectiveScope(string rawInstallScope)
        {
            if (rawInstallScope.Equals("both", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "installScope: both is no longer supported. " +
                    "Use installScope: perUser or installScope: perMachine, and use Flags " +
                    "to produce separate Packages if you need both variants. " +
                    "See docs/adr/0004-remove-both-scope.md for the migration path.");

            return rawInstallScope;
        }

        /// <summary>
        /// Maps the effective install scope to the WiX Package Scope.
        /// </summary>
        internal static InstallScope ToWixInstallScope(string effectiveScope)
        {
            if (effectiveScope.Equals("perMachine", StringComparison.OrdinalIgnoreCase))
                return InstallScope.perMachine;
            if (effectiveScope.Equals("perUserOrMachine", StringComparison.OrdinalIgnoreCase))
                return InstallScope.perUserOrMachine;
            return InstallScope.perUser;
        }

        /// <summary>
        /// Resolves product.installDir (or the Manufacturer\Name default) to a rooted path.
        /// <para>
        /// A relative path, and AlliePack's own <c>[ProgramFiles]</c> token, are rooted at
        /// the platform's Program Files folder -- except under perUser, where they are rooted
        /// at <c>[LocalAppDataFolder]\Programs</c>.  A WiX perUser package leaves ALLUSERS
        /// empty, so MSI does not redirect Program Files, and a non-admin install there fails.
        /// Explicit WiX folder properties pass through unchanged.
        /// </para>
        /// </summary>
        internal static string ResolveInstallPath(string configured, string defaultSubPath, bool perUser, bool is64)
        {
            string path = (string.IsNullOrEmpty(configured) ? defaultSubPath : configured).Replace('/', '\\');
            string root = perUser ? "[LocalAppDataFolder]\\Programs"
                        : is64    ? "[ProgramFiles64Folder]"
                        :           "[ProgramFilesFolder]";

            if (path.StartsWith("[ProgramFiles]\\", StringComparison.OrdinalIgnoreCase))
                path = root + "\\" + path.Substring("[ProgramFiles]\\".Length);

            if (!path.Contains("[") && !Path.IsPathRooted(path))
                path = Path.Combine(root, path);

            return path;
        }

        /// <summary>
        /// WiX folder properties a non-admin cannot write to.  A perUser package installs
        /// without elevation, so files placed under these fail at install time.
        /// </summary>
        private static readonly string[] MachineOnlyFolders =
        {
            "[ProgramFilesFolder]", "[ProgramFiles64Folder]", "[ProgramFiles6432Folder]",
            "[CommonFilesFolder]", "[CommonFiles64Folder]", "[CommonFiles6432Folder]",
            "[CommonAppDataFolder]", "[CommonDesktopFolder]", "[CommonProgramMenuFolder]",
            "[CommonStartupFolder]", "[CommonStartMenuFolder]", "[CommonTemplatesFolder]",
            "[WindowsFolder]", "[SystemFolder]", "[System64Folder]", "[System16Folder]",
            "[FontsFolder]", "[WindowsVolume]",
        };

        internal static bool IsMachineOnlyPath(string path)
        {
            string p = path.Trim().Replace('/', '\\');
            return MachineOnlyFolders.Any(f =>
                p.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Lists what in a perUser package needs admin rights: machine-only install paths,
        /// HKLM / HKU registry values, machine environment variables and Windows services.
        /// They build fine but fail when a non-admin installs the package.
        /// </summary>
        internal List<string> FindPerUserAdminRequirements(string installPath)
        {
            var issues = new List<string>();

            void CheckPath(string what, string? path)
            {
                if (!string.IsNullOrEmpty(path) && IsMachineOnlyPath(path!))
                    issues.Add($"{what} '{path}' is a per-machine location");
            }

            void CheckContent(string where, List<RegistryConfig> registry, List<EnvVarConfig> environment,
                              List<ServiceConfig> services, List<FileGroupConfig> groups, List<ShortcutInfo> shortcuts)
            {
                foreach (var reg in registry)
                {
                    var hive = ParseRegistryHive(reg.Root);
                    if (hive == RegistryHive.LocalMachine || hive == RegistryHive.Users)
                        issues.Add($"{where}registry value '{reg.Root}\\{reg.Key}' is outside HKCU");
                }
                foreach (var ev in environment)
                    if (ev.Scope != null && ev.Scope.Resolve(_activeFlags).Equals("machine", StringComparison.OrdinalIgnoreCase))
                        issues.Add($"{where}environment variable '{ev.Name}' has scope: machine");
                foreach (var svc in services)
                    issues.Add($"{where}service '{svc.Name}' installs a Windows service");
                foreach (var g in groups)
                    CheckPath($"{where}group '{g.Id}' destination", g.DestinationDir);
                foreach (var sc in shortcuts)
                    CheckPath($"{where}shortcut '{sc.Name}' folder", sc.Folder);
            }

            CheckPath("installDir", installPath);
            foreach (var d in _config.Directories)
                if (string.IsNullOrEmpty(d.Type))
                    CheckPath($"directory '{d.Id}'", d.Path.Resolve(_activeFlags));
            CheckContent("", _config.Registry, _config.Environment, _config.Services, _config.Groups, _config.Shortcuts);
            foreach (var fc in _config.Features)
                CheckContent($"feature '{fc.Id}': ", fc.Registry, fc.Environment, fc.Services, fc.Groups, fc.Shortcuts);

            return issues;
        }

        // The report's one-line description of a signing key.
        private static string DescribeSigningMethod(SigningConfig p) =>
            !string.IsNullOrEmpty(p.Thumbprint) ? $"thumbprint ({p.Thumbprint})"
            : !string.IsNullOrEmpty(p.Pfx)      ? $"pfx ({p.Pfx})"
            : p.Azure != null                   ? $"azure ({p.Azure.Account} / {p.Azure.CertificateProfile})"
            : !string.IsNullOrEmpty(p.Command)  ? "command"
            : SigningHelper.DescribeAutoCertificate();

        /// <summary>
        /// Warns about each perUser admin requirement, or fails the build under --strict.
        /// </summary>
        internal static void ReportPerUserAdminRequirements(List<string> issues, bool strict)
        {
            if (issues.Count == 0) return;

            const string why = "a perUser package installs without elevation, so a non-admin install will fail";
            if (strict)
                throw new InvalidOperationException(
                    "installScope: perUser, but the package needs admin rights (" + why + "), and --strict " +
                    "makes that an error:" + Environment.NewLine + "  " +
                    string.Join(Environment.NewLine + "  ", issues) + Environment.NewLine +
                    "Use installScope: perUserOrMachine or perMachine, or move these to per-user locations.");

            foreach (var issue in issues)
                Console.WriteLine($"Warning: installScope: perUser: {issue}; {why}.");
        }

        /// <summary>
        /// Returns the resolved absolute path for a DirectoryConfig entry.
        /// When Type is set, the well-known base is resolved against the current
        /// effective scope; otherwise the Path conditional string is used.
        /// </summary>
        private string ResolveDirectoryPath(DirectoryConfig dir, bool isMachine)
        {
            if (!string.IsNullOrEmpty(dir.Type))
            {
                string basePath = GetWellKnownBase(dir.Type!, isMachine);
                string sub = dir.SubPath ?? string.Empty;
                return string.IsNullOrEmpty(sub) ? basePath : basePath + "\\" + sub;
            }
            return dir.Path.Resolve(_activeFlags).Replace('/', '\\');
        }

        /// <summary>
        /// Returns the per-user or per-machine WiX folder property for a well-known
        /// directory type.
        /// </summary>
        private static string GetWellKnownBase(string type, bool isMachine)
        {
            switch (type.ToLowerInvariant())
            {
                case "config":
                    return isMachine ? "[CommonAppDataFolder]"     : "[AppDataFolder]";
                case "localdata":
                    return isMachine ? "[CommonAppDataFolder]"     : "[LocalAppDataFolder]";
                case "psmodules51":
                    return isMachine
                        ? "[ProgramFiles64Folder]\\WindowsPowerShell\\Modules"
                        : "[PersonalFolder]\\WindowsPowerShell\\Modules";
                case "psmodules7":
                    return isMachine
                        ? "[ProgramFiles64Folder]\\PowerShell\\7\\Modules"
                        : "[PersonalFolder]\\PowerShell\\Modules";
                case "desktop":
                    return isMachine ? "[CommonDesktopFolder]"     : "[DesktopFolder]";
                case "startmenu":
                    return isMachine ? "[CommonProgramMenuFolder]" : "[ProgramMenuFolder]";
                case "startup":
                    return isMachine ? "[CommonStartupFolder]"     : "[StartupFolder]";
                default:
                    Console.WriteLine($"Warning: Unknown directory type '{type}'");
                    return string.Empty;
            }
        }

        private string ResolvePath(string path, string installPath)
        {
            string result = path.Replace('/', '\\');
            int searchPos = 0;

            while (true)
            {
                int start = result.IndexOf('[', searchPos);
                if (start == -1) break;
                int end = result.IndexOf(']', start);
                if (end == -1) break;

                string alias = result.Substring(start, end - start + 1);
                string? replacement = null;

                if (alias.Equals("[INSTALLDIR]", StringComparison.OrdinalIgnoreCase))
                {
                    replacement = installPath;
                }
                else if (_config.Aliases.TryGetValue(alias.Trim('[', ']'), out string? value))
                {
                    replacement = value;
                }
                else if (IsStandardWixProperty(alias))
                {
                    // Stay as is, just move past it
                    searchPos = end + 1;
                    continue;
                }
                else
                {
                    throw new Exception($"Invalid or unknown alias: {alias}");
                }

                if (replacement != null)
                {
                    result = result.Substring(0, start) + replacement + result.Substring(end + 1);
                    // If replacement contains the same alias, move past it to avoid loop
                    if (replacement.IndexOf(alias, StringComparison.OrdinalIgnoreCase) != -1)
                        searchPos = start + replacement.Length;
                }
            }

            return result;
        }

        internal static string ResolveFolder(string folder, bool isMachine)
        {
            // Step 1: resolve well-known name aliases (startmenu, desktop, startup).
            // isMachine is not needed here: Windows Installer has no all-users variants of
            // these folders. ProgramMenuFolder, DesktopFolder and StartupFolder point at the
            // All Users profile when ALLUSERS is set, which the install scope decides.
            switch (folder.Trim().ToLowerInvariant())
            {
                case "startmenu": folder = "[ProgramMenuFolder]"; break;
                case "desktop":   folder = "[DesktopFolder]";     break;
                case "startup":   folder = "[StartupFolder]";     break;
            }

            string result = folder.Replace('/', '\\');

            // Step 2: convert WiX bracket properties to WixSharp % keywords (WixSharp
            // requires % form for its shortcut Dir entities; a bracket form becomes a
            // literal folder named "[...]" under TARGETDIR). The Common* spellings are not
            // Windows Installer properties; they are accepted as the same folders.
            var keywords = new[]
            {
                ("[ProgramMenuFolder]",       "%ProgramMenu%"),
                ("[CommonProgramMenuFolder]", "%ProgramMenu%"),
                ("[DesktopFolder]",           "%Desktop%"),
                ("[CommonDesktopFolder]",     "%Desktop%"),
                ("[Desktop]",                 "%Desktop%"),
                ("[StartupFolder]",           "%Startup%"),
                ("[CommonStartupFolder]",     "%Startup%"),
            };
            foreach (var (property, keyword) in keywords)
            {
                if (result.StartsWith(property, StringComparison.OrdinalIgnoreCase))
                    return keyword + result.Substring(property.Length);
            }

            return result;
        }

        private bool IsStandardWixProperty(string alias)
        {
            string[] standard =
            {
                "[ProgramFilesFolder]", "[ProgramFiles64Folder]", "[CommonFilesFolder]",
                "[AppDataFolder]", "[LocalAppDataFolder]", "[CommonAppDataFolder]",
                "[ProgramMenuFolder]", "[CommonProgramMenuFolder]",
                "[DesktopFolder]", "[CommonDesktopFolder]",
                "[StartupFolder]", "[CommonStartupFolder]",
                "[PersonalFolder]", "[TempFolder]",
            };
            return standard.Any(s => s.Equals(alias, StringComparison.OrdinalIgnoreCase));
        }

        private void GenerateReport(Project project, List<WixEntity> entities)
        {
            string rawScope      = _config.Product.InstallScope.Resolve(_activeFlags);
            string effectiveScope = ComputeEffectiveScope(rawScope);
            bool isMachineReport  = effectiveScope.Equals("perMachine", StringComparison.OrdinalIgnoreCase);

            Console.WriteLine("--- AlliePack MSI Content Report ---");
            Console.WriteLine($"Product: {project.Name}");
            Console.WriteLine($"Manufacturer: {project.ControlPanelInfo.Manufacturer}");
            Console.WriteLine($"Version: {project.Version}");
            Console.WriteLine($"UpgradeCode: {project.GUID}");
            if (_activeFlags.Any())
                Console.WriteLine($"Active flags: {string.Join(", ", _activeFlags)}");
            Console.WriteLine($"Install scope: {effectiveScope}");
            if (!string.IsNullOrEmpty(_config.Product.LicenseFile))
                Console.WriteLine($"License file: {_config.Product.LicenseFile}");
            Console.WriteLine("------------------------------------");

            foreach (var entity in entities)
            {
                PrintEntity(entity, 0);
            }

            if (_config.Environment.Any())
            {
                Console.WriteLine("Environment Variables:");
                foreach (var ev in _config.Environment)
                {
                    string evScope;
                    if (ev.Scope != null)
                        evScope = ev.Scope.Resolve(_activeFlags);
                    else
                        evScope = isMachineReport ? "machine" : "user";
                    Console.WriteLine($"  [{evScope}] {ev.Name} = {ev.Value.Resolve(_activeFlags)}");
                }
            }

            if (_config.Shortcuts.Any())
            {
                Console.WriteLine("Shortcuts:");
                foreach (var s in _config.Shortcuts)
                {
                    string folder = ResolveFolder(s.Folder, isMachineReport);
                    Console.WriteLine($"  [{s.Name}]  folder={folder}");
                    Console.WriteLine($"    target: {s.Target}");
                    if (!string.IsNullOrEmpty(s.Description))
                        Console.WriteLine($"    description: {s.Description}");
                    if (!string.IsNullOrEmpty(s.Icon))
                        Console.WriteLine($"    icon: {s.Icon}");
                }
            }

            if (_config.Wix?.Fragments.Any() == true)
            {
                Console.WriteLine("WiX XML Fragments (escape hatch):");
                foreach (var f in _config.Wix.Fragments)
                {
                    if (!string.IsNullOrWhiteSpace(f.File))
                        Console.WriteLine($"  [file]   {f.File}");
                    else if (!string.IsNullOrWhiteSpace(f.Inline))
                        Console.WriteLine($"  [inline] {f.Inline!.Trim().Split('\n')[0].Trim()}...");
                }
            }

            if (_config.Services.Any())
            {
                Console.WriteLine("Windows Services:");
                foreach (var svc in _config.Services)
                {
                    string startLabel = svc.Start.ToLowerInvariant() == "auto" && svc.DelayedAutoStart == true
                        ? "auto (delayed)"
                        : svc.Start;
                    Console.WriteLine($"  [{svc.Name}]  start={startLabel}  account={svc.Account}");
                    Console.WriteLine($"    executable: {svc.Executable}");
                    if (svc.OnFailure != null)
                        Console.WriteLine($"    on failure: {svc.OnFailure.First} / {svc.OnFailure.Second} / {svc.OnFailure.Third}");
                    if (svc.DependsOn.Any())
                        Console.WriteLine($"    depends on: {string.Join(", ", svc.DependsOn)}");
                }
            }

            if (_config.Registry.Any())
            {
                bool platformWin64 = _config.Product.Platform.Equals("x64", StringComparison.OrdinalIgnoreCase)
                    || _config.Product.Platform.Equals("arm64", StringComparison.OrdinalIgnoreCase);
                Console.WriteLine("Registry Values:");
                foreach (var reg in _config.Registry)
                {
                    bool effectiveWin64 = reg.Win64 ?? platformWin64;
                    string bitNote = reg.Win64.HasValue ? $" [win64={reg.Win64.Value}]" : string.Empty;
                    string val = reg.Value.Resolve(_activeFlags);
                    Console.WriteLine($"  [{reg.Root}\\{reg.Key}]{bitNote}");
                    string displayName = string.IsNullOrEmpty(reg.Name) ? "(Default)" : reg.Name;
                    Console.WriteLine($"    {displayName} ({reg.Type}) = {val}");
                }
            }

            if (_config.FileAssociations.Any())
            {
                Console.WriteLine("File Associations:");
                foreach (var fa in _config.FileAssociations)
                {
                    string progId = string.IsNullOrEmpty(fa.ProgId) ? fa.Extension : fa.ProgId!;
                    Console.WriteLine($"  .{fa.Extension} -> {progId} -> {fa.File}");
                    foreach (var verb in fa.Verbs)
                        Console.WriteLine($"    {verb.Id}: {verb.Args}");
                    if (!fa.Verbs.Any())
                        Console.WriteLine("    open: \"%1\" (default)");
                }
            }

            if (_config.CustomActions.Any())
            {
                Console.WriteLine("Custom Actions (run during install, waited for):");
                foreach (var ca in _config.CustomActions)
                    Console.WriteLine($"  {ca.File} {ca.Args}  after {ca.After}, " +
                        $"{(ca.Elevated ? "elevated" : "as the user")}, on error {ca.OnError}, " +
                        $"if {(IsWhenRemoved(ca) ? "the file is being removed" : string.IsNullOrWhiteSpace(ca.Condition) ? "the file is installed (default)" : ca.Condition)}");
            }

            if (_config.CopyFiles.Any())
            {
                Console.WriteLine("Copy Files (existing files copied at install unless the name is taken, removed on uninstall if copied):");
                foreach (var cf in _config.CopyFiles)
                    Console.WriteLine($"  {cf.SourceName} -> {cf.DestinationName}  (beside {cf.File})");
            }

            if (_config.Requires.Any())
            {
                Console.WriteLine("Requires (checked before install):");
                foreach (var req in _config.Requires)
                {
                    string bits = req.Registry.Bitness is int b ? $" [{b}-bit view]" : string.Empty;
                    string value = string.IsNullOrEmpty(req.Registry.Value) ? "(Default)" : req.Registry.Value!;
                    string file = string.IsNullOrEmpty(req.File) ? string.Empty : $" containing {req.File}";
                    Console.WriteLine($"  {req.Name}: directory in [{req.Registry.Root}\\{req.Registry.Key}] {value}{bits}{file}");
                }
            }

            if (_config.Groups.Any())
            {
                // A group whose destination resolves under [INSTALLDIR] installs into the
                // install tree, not outside it, so the two are reported separately rather
                // than under one heading that would be wrong for half of them.
                // Resolve exactly as the build path does -- same trimming, same bracket
                // handling, same named lookup -- so the report cannot disagree with what
                // actually gets installed.
                var reportDirMap = _config.Directories
                    .ToDictionary(dir => dir.Id, dir => ResolveDirectoryPath(dir, isMachineReport),
                                  StringComparer.OrdinalIgnoreCase);

                var groupDests = _config.Groups
                    .Select(g => (
                        Group: g,
                        Dest: TryResolveGroupDestination(g.DestinationDir, reportDirMap, out var resolved)
                            ? resolved
                            : g.DestinationDir))
                    .ToList();

                void WriteGroups(string heading, List<(FileGroupConfig Group, string Dest)> items)
                {
                    if (!items.Any()) return;
                    Console.WriteLine(heading);
                    foreach (var (group, dest) in items)
                    {
                        string condNote = group.Condition != null ? $" [condition: {group.Condition}]" : "";
                        Console.WriteLine($"  [{group.Id}] -> {dest}{condNote}");
                        foreach (var item in group.Files)
                            Console.WriteLine($"    {item.Source}{(item.Rename != null ? $" (as {item.Rename})" : "")}");
                    }
                }

                WriteGroups("File Groups (in INSTALLDIR):",
                    groupDests.Where(x => IsInstallDirDestination(x.Dest)).ToList());
                WriteGroups("File Groups (outside INSTALLDIR):",
                    groupDests.Where(x => !IsInstallDirDestination(x.Dest)).ToList());
            }

            var sig  = _signing;
            var plan = _signPlan;
            bool anySigning = sig != null && (sig.SignPackage || (plan != null && plan.Files.Count > 0));
            if (!anySigning && (_config.Signing != null || _options.NoSign ||
                                !string.IsNullOrWhiteSpace(_options.SignFiles) || !string.IsNullOrWhiteSpace(_options.SignPackage)))
            {
                Console.WriteLine("Code Signing: off (no files and no MSI to sign)");
            }
            else if (anySigning)
            {
                var p = sig!.Provider;
                Console.WriteLine("Code Signing:");
                Console.WriteLine($"  files     : default {SigningHelper.Name(sig.DefaultFileMode)}" +
                                  (sig.FileModeFromCommandLine ? " (--sign-files; entry sign: values ignored)" : ""));
                // The files' key is used only when files will be signed; otherwise the
                // automatic choice is never made for it, so do not report on it.
                bool filesKeyUsed = plan != null && plan.Files.Count > 0;
                if (filesKeyUsed)
                {
                    Console.WriteLine($"  method    : {DescribeSigningMethod(p)}");
                    if (!string.IsNullOrEmpty(p.TimestampUrl))
                        Console.WriteLine($"  timestamp : {p.TimestampUrl}");
                    if (!string.IsNullOrEmpty(p.SignToolPath))
                        Console.WriteLine($"  signtool  : {p.SignToolPath}");
                }
                if (!sig.SignPackage)
                    Console.WriteLine("  package   : not signed");
                else
                {
                    var k = sig.Package;
                    Console.WriteLine(filesKeyUsed && sig.PackageInherits
                        ? "  package   : signed, same key"
                        : $"  package   : signed with {DescribeSigningMethod(k)}");
                    if (!string.IsNullOrEmpty(k.TimestampUrl) && (!filesKeyUsed || k.TimestampUrl != p.TimestampUrl))
                        Console.WriteLine($"    timestamp: {k.TimestampUrl}");
                }
                if (plan != null)
                {
                    int always = plan.Files.Count(f => f.Mode == FileSignMode.Always);
                    Console.WriteLine($"  to sign   : {plan.Files.Count} file(s) ({always} always, {plan.Files.Count - always} ifUnsigned), " +
                                      (sig.InPlace ? "in place" : $@"as copies in obj\AlliePack\{_resolver.YamlFileStem}\signed"));
                    if (plan.Filtered > 0)   Console.WriteLine($"    filtered: {plan.Filtered} by signing.files include/exclude");
                    if (plan.Unsignable > 0) Console.WriteLine($"    skipped : {plan.Unsignable} not signable");
                    if (_options.IsVerbose)
                        foreach (var f in plan.Files)
                            Console.WriteLine($"    {SigningHelper.Name(f.Mode),-10} {f.Source}");
                }
            }

            if (_config.Features.Any())
            {
                Console.WriteLine($"Features ({_config.Features.Count}):");
                foreach (var fc in _config.Features)
                {
                    string defaultLabel = fc.Default ? "on" : "off";
                    Console.WriteLine($"  [{fc.Id}]  name={fc.Name}  default={defaultLabel}  display={fc.Display}");
                    if (!string.IsNullOrEmpty(fc.Description))
                        Console.WriteLine($"    description: {fc.Description}");
                    if (fc.OnlyIf != null)
                        Console.WriteLine($"    only if    : {fc.OnlyIf.File} exists");
                    if (fc.Structure.Any())
                        Console.WriteLine($"    structure  : {fc.Structure.Count} element(s)");
                    if (fc.Shortcuts.Any())
                        Console.WriteLine($"    shortcuts  : {fc.Shortcuts.Count}");
                    if (fc.Services.Any())
                    {
                        Console.WriteLine($"    services   :");
                        foreach (var svc in fc.Services)
                        {
                            string startLabel = svc.Start.ToLowerInvariant() == "auto" && svc.DelayedAutoStart == true
                                ? "auto (delayed)" : svc.Start;
                            Console.WriteLine($"      [{svc.Name}]  start={startLabel}  account={svc.Account}");
                        }
                    }
                    if (fc.Registry.Any())
                        Console.WriteLine($"    registry   : {fc.Registry.Count} value(s)");
                    if (fc.Environment.Any())
                        Console.WriteLine($"    environment: {fc.Environment.Count} variable(s)");
                    if (fc.Groups.Any())
                        Console.WriteLine($"    groups     : {fc.Groups.Count}");
                }
            }
        }

        private void PrintEntity(WixEntity entity, int indent)
        {
            string space = new string(' ', indent * 2);
            if (entity is Dir dir)
            {
                string displayName = dir.Name;
                Console.WriteLine($"{space}[Folder] {displayName}");
                foreach (var childDir in dir.Dirs)
                {
                    PrintEntity(childDir, indent + 1);
                }
                foreach (var childFile in dir.Files)
                {
                    PrintEntity(childFile, indent + 1);
                }
            }
            else if (entity is File file)
            {
                string displayName = file.Name;
                if (Path.IsPathRooted(displayName)) displayName = Path.GetFileName(displayName);
                Console.WriteLine($"{space}[File] {displayName}");
                if (file.Shortcuts != null)
                {
                    foreach (var s in file.Shortcuts)
                    {
                        Console.WriteLine($"{space}  (Shortcut) {s.Name}");
                    }
                }
            }
        }

    }
}
