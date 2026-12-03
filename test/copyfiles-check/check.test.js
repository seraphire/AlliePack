// Runs src/AlliePack/CopyFilesCheck.js (the copyFiles ownership custom action, issue #60)
// against a fake Windows Installer session, one scenario per case in the issue.
//
//   node test/copyfiles-check/check.test.js
//
// Node is not the MSI script host: JScript's assignment to a parameterised COM property
// (Session.ComponentRequestState(c) = 2) is rewritten into a call before the script runs.
// This checks the decision logic only; the real install behaviour needs Windows.
"use strict";
const fs = require("fs");
const path = require("path");
const assert = require("assert");

const source = fs.readFileSync(path.join(__dirname, "../../src/AlliePack/CopyFilesCheck.js"), "utf8")
    .replace("rec.StringData(0) = ", "rec.setStringData(0, ")
    .replace(/(rec\.setStringData\(0, [^;]*);/, "$1);")
    .replace("Session.ComponentRequestState(component) = 2;", "Session.setComponentRequestState(component, 2);");

const DIR = "C:\\VB6\\";
const COPIES = 'apCheckCopy("apCopy1", "INSTALLDIR", "VB6.EXE", "VB6Ex-Host.exe");';

// files: existing paths.  oldProducts: { code: { rows, components, paths } } where rows are the old
// package's RemoveFile rows [ComponentId, FileName, DirProperty, InstallMode], components its
// Component rows [ComponentId, Attributes, KeyPath, Directory_], and paths the key paths of the
// components that product has installed.
function run({ files = [], requested = 3, installed = null, upgrade = [], oldProducts = {}, failPackage = false }) {
    const existing = new Set(files.map(f => f.toUpperCase()));
    const absent = [];
    const log = [];
    const installer = {
        CreateRecord: () => ({ setStringData: (i, v) => { log.push(v); } }),
        FileAttributes: p => existing.has(p.toUpperCase()) ? 32 : -1,
        ProductInfo: (code, attr) => { assert.strictEqual(attr, "LocalPackage"); return code + ".msi"; },
        OpenDatabase: (pkg, mode) => {
            if (failPackage) throw new Error("access denied");
            assert.strictEqual(mode, 0);
            const old = oldProducts[pkg.replace(/\.msi$/, "")];
            return {
                OpenView: sql => {
                    let rows;
                    if (/FROM `RemoveFile`, `Component`/.test(sql)) rows = old.rows;
                    else {
                        const m = /FROM `Component` WHERE `Directory_` = '(\w+)'$/.exec(sql);
                        assert(m, sql);
                        rows = (old.components || []).filter(c => c[3] === m[1]);
                    }
                    let i = 0;
                    return {
                        Execute: () => {},
                        Fetch: () => i < rows.length ? record(rows[i++]) : null,
                        Close: () => {},
                    };
                },
            };
        },
        ComponentPath: (code, componentId) => (oldProducts[code].paths || {})[componentId] || "",
    };
    function record(row) {
        return { StringData: n => String(row[n - 1]), IntegerData: n => Number(row[n - 1]) };
    }
    const Session = {
        Installer: installer,
        Property: name => name === "INSTALLDIR" ? DIR : name === "WIX_UPGRADE_DETECTED" ? upgrade.join(";") : "",
        EvaluateCondition: cond => {
            const m = /^([$?])(\w+)=3$/.exec(cond);
            assert(m, cond);
            const state = m[1] === "$" ? requested : installed;
            return state === 3 ? 1 : 0;
        },
        Message: () => 0,
        setComponentRequestState: (c, s) => { assert.strictEqual(s, 2); absent.push(c); },
    };
    new Function("Session", source.replace("/*COPIES*/", COPIES))(Session);
    return { copied: absent.length === 0, log };
}

const SRC = DIR + "VB6.EXE", DEST = DIR + "VB6Ex-Host.exe";
const OLD = "{11111111-1111-1111-1111-111111111111}";
// An old version built with this check: the owner component {C0} (registry key path) and the
// anchor {ANCHOR} (file key path) in INSTALLDIR, installed in oldDir.
function oldOwner(ownsCopy, oldDir = DIR) {
    const paths = { "{ANCHOR}": oldDir + "VB6Ex.exe" };
    if (ownsCopy) paths["{C0}"] = "02:\\Software\\AlliePack\\CopyFiles\\X\\INSTALLDIR\\VB6Ex-Host.exe";
    return {
        rows: [["{C0}", "VB6Ex-Host.exe", "INSTALLDIR", 2]],
        components: [["{C0}", 4, "apCopy1Reg", "INSTALLDIR"], ["{ANCHOR}", 0, "apFile1", "INSTALLDIR"]],
        paths,
    };
}

const cases = {
    "script holds no square brackets (Windows Installer could format them)"() {
        assert(!/[\[\]]/.test(fs.readFileSync(path.join(__dirname, "../../src/AlliePack/CopyFilesCheck.js"), "utf8")));
    },
    "fresh install, no file: copies"() {
        assert(run({ files: [SRC] }).copied);
    },
    "fresh install, source missing: no copy, no claim"() {
        const r = run({ files: [] });
        assert(!r.copied);
        assert(/source .* is missing/.test(r.log.join()));
    },
    "fresh install over a foreign file: left alone"() {
        const r = run({ files: [SRC, DEST] });
        assert(!r.copied);
        assert(/already exists and is not this product's/.test(r.log.join()));
    },
    "repair, copy is ours: kept"() {
        assert(run({ files: [SRC, DEST], installed: 3 }).copied);
    },
    "repair after the copy was deleted: copied again"() {
        assert(run({ files: [SRC], installed: 3 }).copied);
    },
    "component not being installed (feature off, uninstall): untouched"() {
        assert(run({ files: [SRC, DEST], requested: 2 }).copied);
    },
    "major upgrade from a version that made the copy: copied again"() {
        assert(run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: oldOwner(true) } }).copied);
    },
    "major upgrade from a pre-#60 version (removal in the anchor component): copied again"() {
        assert(run({
            files: [SRC, DEST], upgrade: [OLD],
            oldProducts: { [OLD]: {
                rows: [["{ANCHOR}", "VB6EX-~1.EXE|VB6Ex-Host.exe", "INSTALLDIR", 2]],
                components: [["{ANCHOR}", 0, "apFile1", "INSTALLDIR"]],
                paths: { "{ANCHOR}": DIR + "VB6Ex.exe" },
            } },
        }).copied);
    },
    "major upgrade where the old version found a foreign file: still left alone"() {
        assert(!run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: oldOwner(false) } }).copied);
    },
    "major upgrade, old version installed in another folder: foreign here"() {
        assert(!run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: oldOwner(true, "D:\\Other\\") } }).copied);
    },
    "major upgrade, old folder cannot be established: foreign"() {
        const old = oldOwner(true);
        old.components = old.components.filter(c => c[0] !== "{ANCHOR}");
        assert(!run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: old } }).copied);
    },
    "major upgrade, old folder differs only in case: ours"() {
        assert(run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: oldOwner(true, DIR.toLowerCase()) } }).copied);
    },
    "major upgrade, old version removes the name in another directory Id: foreign here"() {
        const old = oldOwner(true);
        old.rows = [["{C0}", "VB6Ex-Host.exe", "BINDIR", 2]];
        assert(!run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: old } }).copied);
    },
    "major upgrade, old version removes it only on install: foreign"() {
        const old = oldOwner(true);
        old.rows = [["{C0}", "VB6Ex-Host.exe", "INSTALLDIR", 1]];
        assert(!run({ files: [SRC, DEST], upgrade: [OLD], oldProducts: { [OLD]: old } }).copied);
    },
    "major upgrade, old package unreadable: does not copy over the file"() {
        const r = run({ files: [SRC, DEST], upgrade: [OLD], failPackage: true });
        assert(!r.copied);
        assert(/could not check/.test(r.log.join()));
    },
    "file names compare case-insensitively"() {
        assert(!run({ files: [SRC, DIR + "vb6ex-host.EXE"] }).copied);
    },
};

let failed = 0;
for (const [name, fn] of Object.entries(cases)) {
    try { fn(); console.log("ok   " + name); }
    catch (e) { failed++; console.log("FAIL " + name + "\n     " + e.message); }
}
console.log(`${Object.keys(cases).length - failed} passed, ${failed} failed`);
process.exit(failed ? 1 : 0);
