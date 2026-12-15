"""One hash over every file that can change a build of this checkout, for the records to name their sources."""

import hashlib
import os
import subprocess
import xml.etree.ElementTree as ET
from pathlib import Path


def digest(paths, root):
    result = hashlib.sha256()
    for path in sorted(set(paths)):
        result.update(str(path.relative_to(root)).encode() + b"\0")
        data = path.read_bytes() if path.is_file() else None
        result.update(hashlib.sha256(data).digest() if data is not None else b"<missing>")
    return result.hexdigest()


def source_files(root):
    listing = subprocess.check_output(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], cwd=root)
    paths = [root / os.fsdecode(name) for name in listing.split(b"\0") if name]
    # Git ignore rules do not control Compile's implicit globs. An ignored .cs file
    # still affects a build, so include build inputs inside every solution project.
    folders = [(root / project.attrib["Path"]).parent for project in ET.parse(root / "nami.slnx").iter("Project")]
    folders += [root / "contracts", root / "src/nami.mcp"]
    generated = {root / "contracts/json-schema", root / "contracts/openapi", root / "src/nami.mcp/src/contracts/generated"}
    for folder in folders:
        for directory, children, files in os.walk(folder):
            children[:] = [name for name in children if name not in {"bin", "obj", "artifacts", "node_modules", ".git", "dist", "__pycache__"}
                           and Path(directory, name) not in generated]
            paths.extend(Path(directory, name) for name in files
                         if Path(name).suffix in {".cs", ".csproj", ".props", ".targets", ".proto", ".resx", ".json", ".tsp", ".ts", ".mts", ".cts", ".js", ".mjs", ".yaml", ".yml", ".lean"}
                         or name == ".editorconfig")
    return paths


def sources(root):
    return digest(source_files(root), root)
