import json
import os
import re
import sys

SKIPPED_DIRS = {".git", ".github"}
SEMVER = re.compile(r"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$")
GUID = re.compile(r"^guid: ([0-9a-f]{32})\s*$", re.M)
UNITY_CLASS = re.compile(
    r"\bclass\s+(\w+)\s*(?:<[^>{]*>)?\s*:\s*([^{]+)\{")
UNITY_BASES = {"MonoBehaviour", "ScriptableObject", "EditorWindow", "StateMachineBehaviour"}
EXTERNAL_ASMDEF_PREFIXES = ("Unity.", "UnityEngine.", "UnityEditor.")
EXTERNAL_ASMDEFS = {"SA.Motion.Unity"}
PRECOMPILED_FROM = {
    "SA.Motion.dll": "com.sa.motion.unity",
    "SA.Animation.dll": "com.sa.motion.unity",
    "SA.Animation.Content.dll": "com.sa.motion.unity",
    "SA.Shape.dll": "com.sa.motion.unity",
    "Newtonsoft.Json.dll": "com.unity.nuget.newtonsoft-json",
    "nunit.framework.dll": None,
}
ASMDEF_FROM = {
    "SA.Motion.Unity": "com.sa.motion.unity",
    "Unity.Entities": "com.unity.entities",
    "Unity.Entities.Graphics": "com.unity.entities.graphics",
}
DOC_PATH = re.compile(r"`((?:Runtime|Editor|Tests|Shape|Samples~|Documentation~|docs)/[^`\s<>*]+\.[A-Za-z]+)`")
DOCS = ("README.md", "CHANGELOG.md", "Documentation~", "Samples~")


def hidden(name):
    return name.startswith(".") or name.endswith("~")


def walk(root):
    for folder, dirs, files in os.walk(root):
        dirs[:] = sorted(d for d in dirs if d not in SKIPPED_DIRS)
        yield folder, dirs, sorted(files)


def imported(root, path):
    rel = os.path.relpath(path, root)
    return not any(hidden(part) for part in rel.split(os.sep))


def check_meta_pairs(root, errors):
    owners = {}
    for folder, dirs, files in walk(root):
        if folder != root and not imported(root, folder):
            continue
        for name in dirs + files:
            path = os.path.join(folder, name)
            if name.endswith(".meta"):
                if not os.path.exists(path[:-5]):
                    errors.append(f"{path}: meta file has no asset")
                    continue
                with open(path, encoding="utf-8") as f:
                    match = GUID.search(f.read())
                if not match:
                    errors.append(f"{path}: no guid")
                elif match.group(1) in owners:
                    errors.append(f"{path}: guid {match.group(1)} also used by {owners[match.group(1)]}")
                else:
                    owners[match.group(1)] = path
            elif not hidden(name) and not os.path.exists(path + ".meta"):
                errors.append(f"{path}: no .meta; Unity ignores it in an immutable Git package")


def check_manifest(root, errors):
    path = os.path.join(root, "package.json")
    try:
        with open(path, encoding="utf-8") as f:
            manifest = json.load(f)
    except (OSError, ValueError) as e:
        errors.append(f"{path}: {e}")
        return None
    for key in ("name", "version", "displayName", "description", "unity", "license"):
        if not manifest.get(key):
            errors.append(f"{path}: missing {key}")
    if manifest.get("name") != "com.sa.unity":
        errors.append(f"{path}: name is {manifest.get('name')}, expected com.sa.unity")
    if not SEMVER.match(str(manifest.get("version", ""))):
        errors.append(f"{path}: version {manifest.get('version')} is not semver")
    for name, version in manifest.get("dependencies", {}).items():
        if not SEMVER.match(str(version)):
            errors.append(f"{path}: dependency {name} version {version} is not semver")
    for sample in manifest.get("samples", []):
        sample_path = sample.get("path", "")
        if not sample_path.startswith("Samples~/") or not os.path.isdir(os.path.join(root, sample_path)):
            errors.append(f"{path}: sample path {sample_path} is not a folder under Samples~")
    return manifest


def check_changelog(root, manifest, errors):
    path = os.path.join(root, "CHANGELOG.md")
    if not manifest or not os.path.exists(path):
        return
    with open(path, encoding="utf-8") as f:
        lines = f.read().splitlines()
    headings = [lines[i] for i in range(len(lines) - 1) if re.fullmatch(r"-{3,}", lines[i + 1]) and lines[i]]
    versions = [h for h in headings if h != "Unreleased"]
    if not versions or versions[0] != manifest.get("version"):
        top = versions[0] if versions else None
        errors.append(f"{path}: newest version is {top}, package.json says {manifest.get('version')}")


def load_asmdefs(root, errors):
    asmdefs = {}
    for folder, dirs, files in walk(root):
        if not imported(root, folder):
            continue
        for name in files:
            if name.endswith(".asmdef"):
                path = os.path.join(folder, name)
                try:
                    with open(path, encoding="utf-8") as f:
                        data = json.load(f)
                except ValueError as e:
                    errors.append(f"{path}: {e}")
                    continue
                if data.get("name") in asmdefs:
                    errors.append(f"{path}: assembly {data.get('name')} is defined twice")
                if name[:-7] != data.get("name"):
                    errors.append(f"{path}: file name does not match assembly name {data.get('name')}")
                asmdefs[data.get("name")] = (path, data)
    return asmdefs


def editor_only(data):
    return data.get("includePlatforms") == ["Editor"]


def check_asmdefs(root, manifest, asmdefs, errors):
    dependencies = (manifest or {}).get("dependencies", {})
    for name, (path, data) in sorted(asmdefs.items()):
        for ref in data.get("references", []):
            if ref.startswith("GUID:"):
                errors.append(f"{path}: reference {ref} by GUID; use the assembly name")
            elif ref in asmdefs:
                if editor_only(asmdefs[ref][1]) and not editor_only(data):
                    errors.append(f"{path}: runtime assembly references Editor-only {ref}")
            elif not ref.startswith(EXTERNAL_ASMDEF_PREFIXES) and ref not in EXTERNAL_ASMDEFS:
                errors.append(f"{path}: reference {ref} is neither in this package nor a known dependency")
            package = ASMDEF_FROM.get(ref)
            if package and package not in dependencies:
                errors.append(f"{path}: references {ref} but package.json does not depend on {package}")
        precompiled = data.get("precompiledReferences", [])
        if precompiled and not data.get("overrideReferences"):
            errors.append(f"{path}: precompiledReferences without overrideReferences are ignored")
        for dll in precompiled:
            if dll not in PRECOMPILED_FROM:
                errors.append(f"{path}: precompiled {dll} comes from no known dependency")
            elif PRECOMPILED_FROM[dll] and PRECOMPILED_FROM[dll] not in dependencies:
                errors.append(f"{path}: uses {dll} but package.json does not depend on {PRECOMPILED_FROM[dll]}")
        if "nunit.framework.dll" in precompiled and "UNITY_INCLUDE_TESTS" not in data.get("defineConstraints", []):
            errors.append(f"{path}: test assembly without the UNITY_INCLUDE_TESTS define constraint")


def strip_code(text):
    out = re.sub(r"/\*.*?\*/", " ", text, flags=re.S)
    out = re.sub(r'@"(?:[^"]|"")*"', '""', out)
    out = re.sub(r'"(?:\\.|[^"\\\n])*"', '""', out)
    return re.sub(r"//[^\n]*", "", out)


def check_unity_classes(root, errors):
    for folder, dirs, files in walk(root):
        for name in files:
            if not name.endswith(".cs"):
                continue
            path = os.path.join(folder, name)
            with open(path, encoding="utf-8-sig") as f:
                code = strip_code(f.read())
            for match in UNITY_CLASS.finditer(code):
                bases = {b.strip().split(".")[-1].split("<")[0] for b in match.group(2).split(",")}
                if bases & UNITY_BASES and match.group(1) != name[:-3]:
                    kind = sorted(bases & UNITY_BASES)[0]
                    errors.append(f"{path}: {kind} {match.group(1)} must live in {match.group(1)}.cs or it saves as a missing script")


def doc_files(root):
    for entry in DOCS:
        path = os.path.join(root, entry)
        if os.path.isfile(path):
            yield path
        elif os.path.isdir(path):
            for folder, dirs, files in walk(path):
                for name in files:
                    if name.endswith(".md"):
                        yield os.path.join(folder, name)


def check_doc_paths(root, errors):
    for path in doc_files(root):
        with open(path, encoding="utf-8") as f:
            text = f.read()
        for ref in sorted(set(DOC_PATH.findall(text))):
            candidates = [os.path.join(root, ref), os.path.join(os.path.dirname(path), ref)]
            if not any(os.path.exists(c) for c in candidates):
                errors.append(f"{path}: names {ref}, which does not exist")


def validate(root):
    errors = []
    check_meta_pairs(root, errors)
    manifest = check_manifest(root, errors)
    check_changelog(root, manifest, errors)
    asmdefs = load_asmdefs(root, errors)
    check_asmdefs(root, manifest, asmdefs, errors)
    check_unity_classes(root, errors)
    check_doc_paths(root, errors)
    return errors, asmdefs


def main():
    root = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), ".."))
    errors, asmdefs = validate(root)
    for error in errors:
        print(error)
    print(f"{len(errors)} problems; {len(asmdefs)} assemblies checked")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main())
