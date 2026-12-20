import json
import os
import shutil
import tempfile
import unittest

import validate_package as vp

SOURCE = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))


class ValidatePackageTests(unittest.TestCase):
    def setUp(self):
        self.root = os.path.join(tempfile.mkdtemp(), "com.sa.unity")
        shutil.copytree(SOURCE, self.root, ignore=shutil.ignore_patterns(".git"))

    def tearDown(self):
        shutil.rmtree(os.path.dirname(self.root))

    def path(self, *parts):
        return os.path.join(self.root, *parts)

    def write(self, relative, text):
        with open(self.path(*relative.split("/")), "w", encoding="utf-8") as f:
            f.write(text)

    def edit(self, relative, old, new):
        path = self.path(*relative.split("/"))
        with open(path, encoding="utf-8") as f:
            text = f.read()
        self.assertIn(old, text)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text.replace(old, new, 1))

    def edit_json(self, relative, change):
        path = self.path(*relative.split("/"))
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        change(data)
        with open(path, "w", encoding="utf-8") as f:
            json.dump(data, f, indent=4)

    def errors(self):
        return vp.validate(self.root)[0]

    def assertFlags(self, fragment):
        errors = self.errors()
        self.assertTrue(any(fragment in e for e in errors), f"{fragment!r} not in {errors}")

    def test_the_package_as_committed_is_clean(self):
        errors, asmdefs = vp.validate(SOURCE)
        self.assertEqual(errors, [])
        self.assertIn("SA.Runtime", asmdefs)

    def test_the_copy_is_clean(self):
        self.assertEqual(self.errors(), [])

    def test_a_file_without_meta_is_flagged(self):
        self.write("Runtime/Stray.cs", "class Stray { }\n")
        self.assertFlags("Stray.cs: no .meta")

    def test_a_folder_without_meta_is_flagged(self):
        os.makedirs(self.path("Runtime", "Empty"))
        self.assertFlags("Empty: no .meta")

    def test_tilde_and_hidden_entries_need_no_meta(self):
        os.makedirs(self.path("Extra~"))
        self.write("Extra~/notes.md", "x\n")
        self.write(".editorconfig", "root = true\n")
        self.assertEqual(self.errors(), [])

    def test_an_orphan_meta_is_flagged(self):
        os.remove(self.path("plan.md"))
        self.assertFlags("plan.md.meta: meta file has no asset")

    def test_a_duplicate_guid_is_flagged(self):
        shutil.copyfile(self.path("plan.md.meta"), self.path("README.md.meta"))
        self.assertFlags("also used by")

    def test_a_version_that_is_not_semver_is_flagged(self):
        self.edit_json("package.json", lambda d: d.update(version="0.4"))
        self.assertFlags("version 0.4 is not semver")

    def test_a_missing_sample_folder_is_flagged(self):
        self.edit_json("package.json", lambda d: d["samples"][0].update(path="Samples~/Gone"))
        self.assertFlags("sample path Samples~/Gone")

    def test_a_changelog_behind_package_json_is_flagged(self):
        self.edit_json("package.json", lambda d: d.update(version="9.9.9"))
        self.assertFlags("package.json says 9.9.9")

    def test_an_unreleased_section_above_the_version_is_fine(self):
        self.edit("CHANGELOG.md", "", "Unreleased\n----------\n\n- Something.\n\n")
        self.assertEqual(self.errors(), [])

    def test_a_runtime_assembly_referencing_an_editor_one_is_flagged(self):
        self.edit_json("Runtime/SA.Runtime.asmdef", lambda d: d["references"].append("SA.Editor"))
        self.assertFlags("runtime assembly references Editor-only SA.Editor")

    def test_an_unknown_reference_is_flagged(self):
        self.edit_json("Runtime/SA.Runtime.asmdef", lambda d: d["references"].append("TL.Runtime"))
        self.assertFlags("reference TL.Runtime is neither in this package nor a known dependency")

    def test_a_guid_reference_is_flagged(self):
        self.edit_json("Runtime/SA.Runtime.asmdef", lambda d: d["references"].append("GUID:0123"))
        self.assertFlags("reference GUID:0123 by GUID")

    def test_a_dll_from_a_dropped_dependency_is_flagged(self):
        self.edit_json("package.json", lambda d: d["dependencies"].pop("com.unity.nuget.newtonsoft-json"))
        self.assertFlags("uses Newtonsoft.Json.dll but package.json does not depend on com.unity.nuget.newtonsoft-json")

    def test_an_unknown_dll_is_flagged(self):
        self.edit_json("Runtime/SA.Runtime.asmdef", lambda d: d["precompiledReferences"].append("TL.dll"))
        self.assertFlags("precompiled TL.dll comes from no known dependency")

    def test_a_test_assembly_without_the_test_define_is_flagged(self):
        self.edit_json("Tests/Editor/SA.Tests.asmdef", lambda d: d.update(defineConstraints=[]))
        self.assertFlags("without the UNITY_INCLUDE_TESTS define constraint")

    def test_a_monobehaviour_in_a_file_of_another_name_is_flagged(self):
        self.edit("Samples~/Showcase/CrowdAuthoring.cs", "class CrowdAuthoring : MonoBehaviour", "class Crowd : MonoBehaviour")
        self.assertFlags("MonoBehaviour Crowd must live in Crowd.cs")

    def test_a_qualified_scriptable_object_is_flagged(self):
        self.write("Runtime/Extra.cs", "namespace SA { public class Other : UnityEngine.ScriptableObject { } }\n")
        self.assertFlags("ScriptableObject Other must live in Other.cs")

    def test_a_class_named_in_a_comment_or_string_is_not_flagged(self):
        self.write("Runtime/Extra.cs", "// class Other : MonoBehaviour {\nclass Extra { string s = \"class X : MonoBehaviour {\"; }\n")
        errors = [e for e in self.errors() if "must live in" in e]
        self.assertEqual(errors, [])

    def test_a_doc_naming_a_missing_file_is_flagged(self):
        os.remove(self.path("Documentation~", "sharing.md"))
        self.assertFlags("names Documentation~/sharing.md, which does not exist")


if __name__ == "__main__":
    unittest.main()
