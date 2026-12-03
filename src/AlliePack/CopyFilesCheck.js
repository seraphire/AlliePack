// copyFiles ownership check (issue #60).  Embedded by InstallerExtras as an immediate JScript
// custom action, sequenced after CostFinalize in InstallExecuteSequence, so every directory
// property holds its final path.  It only reads state; MoveFiles and RemoveFiles do the work.
//
// Each copyFiles entry lives in its own component (apCopyN) holding the CopyFile, the RemoveFile
// that deletes the copy on uninstall, and a registry key path.  The component being installed
// means "this product owns the copy".  For each such component that is about to be installed,
// the check sets it to absent (no copy, no removal) when:
//   - the source file is missing, so there is nothing to copy, or
//   - a file already has the destination name and no product being removed by this major
//     upgrade will delete it.  That file belongs to someone else.
// A destination file that an older version of this product will delete when the upgrade removes
// it (RemoveExistingProducts runs after InstallInitialize, so before MoveFiles) counts as ours:
// the copy is made again after the old one is removed.  This also covers versions built before
// the check existed, whose copy was removed unconditionally.
//
// The script has no square brackets, not even in comments: if Windows Installer ever formats
// the script text, a property name between brackets would be replaced by its value.  So the
// entries are calls, apCheckCopy(component, directory property, sourceName, destinationName),
// generated at the end of the script in place of the COPIES marker.

var msiMessageTypeInfo = 0x04000000;
var msiOpenDatabaseModeReadOnly = 0;

function apLog(text) {
    var rec = Session.Installer.CreateRecord(0);
    rec.StringData(0) = "copyFiles: " + text;
    Session.Message(msiMessageTypeInfo, rec);
}

function apFileExists(path) {
    var attributes = Session.Installer.FileAttributes(path);
    return attributes != -1 && (attributes & 16) == 0;
}

// Long name of a Filename column value ("SHORT~1.EXE|Long Name.exe" or "Name.exe").
function apLongName(value) {
    var bar = value.indexOf("|");
    return bar < 0 ? value : value.substring(bar + 1);
}

// Folder the old product resolved dirProperty to, from its own registration: the directory of
// the key path of an installed component in that directory whose key path is a file (the anchor
// file's component always is).  Null when it cannot be established.
function apOldDirectory(installer, db, code, dirProperty) {
    var view = db.OpenView(
        "SELECT `ComponentId`, `Attributes`, `KeyPath` FROM `Component` WHERE `Directory_` = '" + dirProperty + "'");
    view.Execute();
    var result = null;
    for (var rec = view.Fetch(); rec != null && result == null; rec = view.Fetch()) {
        var componentId = rec.StringData(1), attributes = rec.IntegerData(2);
        if (componentId == "" || rec.StringData(3) == "") continue;      // unregistered, or folder key path
        if ((attributes & 4) != 0 || (attributes & 32) != 0) continue;   // registry or ODBC key path
        var path = "";
        try { path = installer.ComponentPath(code, componentId); } catch (e) { path = ""; }
        var slash = path.lastIndexOf("\\");
        if (slash >= 0) result = path.substring(0, slash + 1);
    }
    view.Close();
    return result;
}

// True when a product listed in WIX_UPGRADE_DETECTED (about to be removed by this major upgrade)
// will delete the file at dir + destName on uninstall: its cached package has a RemoveFile row for
// that name in dirProperty, on a component that product has installed, and that product resolved
// dirProperty to the same folder as this install.  Anything it cannot establish counts as false.
function apRemovedByUpgrade(dirProperty, dir, destName) {
    var codes = String(Session.Property("WIX_UPGRADE_DETECTED")) + ";";
    var installer = Session.Installer;
    for (var semi = codes.indexOf(";"); semi >= 0; codes = codes.substring(semi + 1), semi = codes.indexOf(";")) {
        var code = codes.substring(0, semi);
        if (code == "") continue;
        var db = installer.OpenDatabase(installer.ProductInfo(code, "LocalPackage"), msiOpenDatabaseModeReadOnly);
        var view = db.OpenView(
            "SELECT `Component`.`ComponentId`, `RemoveFile`.`FileName`, `RemoveFile`.`DirProperty`, `RemoveFile`.`InstallMode` " +
            "FROM `RemoveFile`, `Component` WHERE `RemoveFile`.`Component_` = `Component`.`Component`");
        view.Execute();
        var found = false;
        for (var rec = view.Fetch(); rec != null && !found; rec = view.Fetch()) {
            var componentId = rec.StringData(1);
            if ((rec.IntegerData(4) & 2) == 0) continue;                 // not removed on uninstall
            if (rec.StringData(3) != dirProperty) continue;
            if (apLongName(rec.StringData(2)).toUpperCase() != destName.toUpperCase()) continue;
            if (componentId == "") continue;                             // unregistered: cannot tell
            var path = "";
            try { path = installer.ComponentPath(code, componentId); } catch (e) { path = ""; }
            if (path != "") found = true;
        }
        view.Close();
        if (!found) continue;

        // Same directory Id is not the same folder: the old version may have been installed elsewhere.
        var oldDir = apOldDirectory(installer, db, code, dirProperty);
        if (oldDir != null && oldDir.toUpperCase() == dir.toUpperCase()) return true;
    }
    return false;
}

function apSetAbsent(component) {
    Session.ComponentRequestState(component) = 2;
}

function apCheckCopy(component, dirProperty, sourceName, destName) {
    if (Session.EvaluateCondition("$" + component + "=3") != 1) return;  // not being installed
    if (Session.EvaluateCondition("?" + component + "=3") == 1) return;  // already ours (repair)

    var dir = Session.Property(dirProperty);
    var reason = null;
    try {
        if (!apFileExists(dir + sourceName))
            reason = "source " + dir + sourceName + " is missing";
        else if (apFileExists(dir + destName) && !apRemovedByUpgrade(dirProperty, dir, destName))
            reason = dir + destName + " already exists and is not this product's";
    } catch (e) {
        // Never risk deleting a file this install did not create.
        reason = "could not check " + dir + destName + " (" + e.message + ")";
    }

    if (reason == null) {
        apLog(sourceName + " -> " + dir + destName + ": copying; removed on uninstall.");
    } else {
        apLog(sourceName + " -> " + dir + destName + ": not copied, " + reason + ".");
        apSetAbsent(component);
    }
}

/*COPIES*/
