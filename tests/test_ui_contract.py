"""Frontend v1.0 contract audit, typography (>=13px), zero-jargon copywriting, offline hygiene, and syntax checks."""

from __future__ import annotations

import json
import py_compile
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent.parent
WEB_DIR = PROJECT_ROOT / "web"
SERVER_PY = PROJECT_ROOT / "fanchen_mm" / "server.py"
WORKSHOP_RULES_DIR = PROJECT_ROOT / "workshop_rules_db"
RULES_JSON = PROJECT_ROOT / "rules" / "rules.json"

FORBIDDEN_AUDIENCE_WORDS = (
    "轻度用户",
    "重度用户",
    "普通用户",
    "新手",
    "小白",
    "高玩",
    "专家模式",
    "傻瓜式",
)


class TestUIContractAndHygiene(unittest.TestCase):
    def test_web_app_js_syntax_via_node_check(self) -> None:
        app_js = WEB_DIR / "app.js"
        self.assertTrue(app_js.is_file(), "web/app.js must exist")
        proc = subprocess.run(
            ["node", "--check", str(app_js)],
            capture_output=True,
            text=True,
            timeout=15,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, f"node --check web/app.js failed:\n{proc.stderr}")

    def test_every_api_route_in_web_app_js_exists_in_server_py(self) -> None:
        js_text = (WEB_DIR / "app.js").read_text(encoding="utf-8")
        server_text = SERVER_PY.read_text(encoding="utf-8")

        # Extract all /api/... routes referenced in web/app.js (strip query strings & template suffixes)
        js_routes = set()
        for m in re.finditer(r"""["'`](/api/[a-zA-Z0-9_/\-]+)(?:\?[^"'`]*)?["'`]""", js_text):
            js_routes.add(m.group(1).rstrip("/"))

        self.assertGreaterEqual(len(js_routes), 25, f"Expected >=25 v1.0 API routes in app.js, got {sorted(js_routes)}")

        # Extract all routes handled in server.py (route == "/api/...")
        server_routes = set()
        for m in re.finditer(r"""route\s*==\s*["'](/api/[a-zA-Z0-9_/\-]+)["']""", server_text):
            server_routes.add(m.group(1).rstrip("/"))

        missing = sorted(js_routes - server_routes)
        self.assertEqual(missing, [], f"API routes called by web/app.js missing in server.py: {missing}")

    def test_ugc_overlaps_response_shape_contract_in_app_js(self) -> None:
        """Guard against assigning array `res.overlaps` directly onto `state.ugcOverlaps` object."""
        js_text = (WEB_DIR / "app.js").read_text(encoding="utf-8")
        # server.py returns `{ priority_order, per_npc_overrides, overlaps: [...], ugc_overlaps: {...} }`.
        # In JS `typeof res.overlaps === "object"` is true for an Array!
        bad_pattern = re.search(
            r"""if\s*\(\s*res\.overlaps\s*&&\s*typeof\s+res\.overlaps\s*===\s*["']object["']\s*\)\s*\{\s*state\.ugcOverlaps\s*=\s*res\.overlaps""",
            js_text,
        )
        self.assertIsNone(
            bad_pattern,
            "Bug in web/app.js: `res.overlaps` from POST /api/ugc/priority & /api/ugc/winner is an Array, "
            "so `typeof res.overlaps === 'object'` overwrites `state.ugcOverlaps` with an Array and wipes out overlaps! "
            "Use `res.ugc_overlaps` or `Array.isArray(res.overlaps)` to update `{priority_order, per_npc_overrides, overlaps}`.",
        )

    def test_every_dom_id_in_app_js_exists_in_index_html_with_zero_duplicates(self) -> None:
        js_text = (WEB_DIR / "app.js").read_text(encoding="utf-8")
        html_text = (WEB_DIR / "index.html").read_text(encoding="utf-8")

        raw_html_ids = re.findall(r'\bid\s*=\s*"([^"]+)"', html_text)
        duplicates = sorted({i for i in raw_html_ids if raw_html_ids.count(i) > 1})
        self.assertEqual(duplicates, [], f"Duplicate DOM IDs in web/index.html: {duplicates}")

        html_ids = set(raw_html_ids)
        js_ids = set(re.findall(r'\$\(\s*"([^"]+)"\s*\)', js_text))
        js_ids.update(re.findall(r"\$\(\s*'([^']+)'\s*\)", js_text))
        js_ids.update(re.findall(r'getElementById\(\s*["\']([^"\']+)["\']\s*\)', js_text))

        missing_ids = sorted(js_ids - html_ids)
        self.assertEqual(missing_ids, [], f"DOM IDs queried in web/app.js missing in web/index.html: {missing_ids}")

    def test_zero_font_sizes_below_13px_anywhere(self) -> None:
        """Enforce V1_BLUEPRINT Section 4.2: ZERO font-size rules below 13px (0.8125rem)."""
        violations: list[str] = []
        for target in (WEB_DIR / "styles.css", WEB_DIR / "index.html", WEB_DIR / "app.js"):
            text = target.read_text(encoding="utf-8")
            for m in re.finditer(r"font-size\s*:\s*([0-9]*\.?[0-9]+)\s*(px|rem)\b", text, flags=re.IGNORECASE):
                val = float(m.group(1))
                unit = m.group(2).lower()
                px_equiv = val if unit == "px" else val * 16.0
                if px_equiv < 13.0 - 1e-6:
                    violations.append(f"{target.name}: {m.group(0)} ({px_equiv:.2f}px < 13px)")
        self.assertEqual(violations, [], f"Font sizes below 13px detected: {violations}")

    def test_copywriting_guardrails_zero_jargon_and_light_theme(self) -> None:
        html_text = (WEB_DIR / "index.html").read_text(encoding="utf-8")
        js_text = (WEB_DIR / "app.js").read_text(encoding="utf-8")
        css_text = (WEB_DIR / "styles.css").read_text(encoding="utf-8")

        # Scan HTML, JS, and all backend Python files for forbidden audience/patronizing words
        files_to_scan = [WEB_DIR / "index.html", WEB_DIR / "app.js", *(PROJECT_ROOT / "fanchen_mm").glob("*.py")]
        for fpath in files_to_scan:
            content = fpath.read_text(encoding="utf-8")
            for word in FORBIDDEN_AUDIENCE_WORDS:
                self.assertNotIn(word, content, f"Forbidden audience word '{word}' found in {fpath.name}")

        # Verify primary Mods filter tabs use plain player Chinese, zero raw UGC/BepInEx acronyms
        filters_match = re.search(r'id="mod-filters"[^>]*>(.*?)</div>', html_text, flags=re.DOTALL)
        self.assertIsNotNone(filters_match, "#mod-filters container must exist in web/index.html")
        filters_block = re.sub(r"<[^>]+>", " ", filters_match.group(1))
        for expected_label in ("全部", "功能扩展", "角色外观", "辅助工具", "角色覆盖"):
            self.assertIn(expected_label, filters_block)
        self.assertNotIn("UGC", filters_block)
        self.assertNotIn("BepInEx", filters_block)

        # Verify light theme palette
        self.assertNotIn("#12110f", css_text.lower(), "Legacy dark theme color #12110f still in styles.css")
        self.assertIn("#ffffff", css_text.lower(), "Light theme surface #FFFFFF expected in styles.css")

    def test_index_html_has_zero_external_cdn_dependencies(self) -> None:
        html_text = (WEB_DIR / "index.html").read_text(encoding="utf-8")
        css_text = (WEB_DIR / "styles.css").read_text(encoding="utf-8")

        external_tags = re.findall(
            r"""<(?:script|link)\b[^>]*(?:src|href)\s*=\s*["'](?:https?:)?//[^"']+["'][^>]*>""",
            html_text,
            flags=re.IGNORECASE,
        )
        self.assertEqual(external_tags, [], f"External CDN tags found in web/index.html: {external_tags}")

        external_css = re.findall(
            r"""@import\s+(?:url\()?["']?(?:https?:)?//""",
            css_text,
            flags=re.IGNORECASE,
        )
        self.assertEqual(external_css, [], f"External @import found in web/styles.css: {external_css}")

    def test_bat_launcher_crlf_and_no_bom(self) -> None:
        bat_path = PROJECT_ROOT / "启动凡尘模组盒子.bat"
        self.assertTrue(bat_path.is_file(), "启动凡尘模组盒子.bat must exist")
        raw = bat_path.read_bytes()
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), "Batch file must NOT have UTF-8 BOM")
        self.assertIn(b"\r\n", raw, "Batch file must use Windows CRLF line endings")
        lone_lf = raw.replace(b"\r\n", b"").count(b"\n")
        self.assertEqual(lone_lf, 0, f"Batch file contains {lone_lf} lone LF byte(s)")
        text = raw.decode("utf-8")
        self.assertIn("chcp 65001", text)
        self.assertIn("PYTHONUTF8=1", text)

    def test_workshop_rules_db_hygiene_and_valid_json(self) -> None:
        self.assertTrue(WORKSHOP_RULES_DIR.is_dir(), "workshop_rules_db/ must exist")
        forbidden_exts = {".exe", ".bat", ".ps1", ".dll", ".cmd", ".vbs", ".msi"}
        offending = [
            str(p.relative_to(PROJECT_ROOT))
            for p in WORKSHOP_RULES_DIR.rglob("*")
            if p.is_file() and p.suffix.lower() in forbidden_exts
        ]
        self.assertEqual(offending, [], f"Forbidden binaries/scripts in workshop_rules_db/: {offending}")

        ws_rules_path = WORKSHOP_RULES_DIR / "rules.json"
        self.assertTrue(ws_rules_path.is_file(), "workshop_rules_db/rules.json must exist")
        ws_data = json.loads(ws_rules_path.read_text(encoding="utf-8"))
        local_data = json.loads(RULES_JSON.read_text(encoding="utf-8"))

        self.assertEqual(ws_data.get("schema"), "fanchen_mm_rules_v1")
        self.assertGreaterEqual(len(ws_data.get("npc_names", {})), 35, "rules.json must include full npc_names dictionary")
        self.assertEqual(ws_data, local_data, "workshop_rules_db/rules.json should match rules/rules.json")

    def test_v2_desktop_workshop_tab_and_version_contract(self) -> None:
        html_text = (WEB_DIR / "index.html").read_text(encoding="utf-8")
        js_text = (WEB_DIR / "app.js").read_text(encoding="utf-8")
        server_text = SERVER_PY.read_text(encoding="utf-8")

        self.assertIn('APP_VERSION = "1.3.0"', server_text)
        self.assertIn("v1.3.0", html_text)
        self.assertNotIn("v2.0.0", html_text)
        self.assertNotIn("v2.1.0", html_text)
        readme_text = (PROJECT_ROOT / "README.md").read_text(encoding="utf-8")
        self.assertIn("v1.3.0", readme_text.splitlines()[0])
        self.assertNotIn("v2.0", readme_text)
        self.assertNotIn("已同步 ✓", html_text, "Duplicate checkmark text '已同步 ✓' must not appear next to #top-deploy-icon SVG")
        self.assertNotIn("已同步 ✓", js_text, "Duplicate checkmark text '已同步 ✓' must not appear in web/app.js")
        self.assertIn('id="top-deploy-label">已同步<', html_text)
        for required_ws_route in ("/api/workshop/browse", "/api/workshop/details", "/api/workshop/thumb"):
            self.assertIn(required_ws_route, js_text)
            self.assertIn(required_ws_route, server_text)

        for required_id in (
            "tab-workshop",
            "ws-category-filters",
            "ws-sort-filters",
            "ws-search-input",
            "ws-items-grid",
            "ws-detail-drawer",
            "ws-drawer-desc",
        ):
            self.assertIn(f'id="{required_id}"', html_text)

    def test_all_python_files_compile_cleanly(self) -> None:
        py_files = [
            p
            for p in PROJECT_ROOT.rglob("*.py")
            if "__pycache__" not in p.parts
            and p.relative_to(PROJECT_ROOT).parts[0] not in {"dist", "data", ".git"}
        ]
        self.assertGreaterEqual(len(py_files), 10)
        with tempfile.TemporaryDirectory(prefix="fanchen_pycompile_") as tmp_dir:
            for idx, py_file in enumerate(py_files):
                cfile = Path(tmp_dir) / f"chk_{idx}.pyc"
                py_compile.compile(str(py_file), cfile=str(cfile), doraise=True)


if __name__ == "__main__":
    unittest.main()
