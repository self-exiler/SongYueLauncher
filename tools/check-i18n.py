"""国际化译文表覆盖率校验（SRS v3.6 §12.5）。

用法：python tools/check-i18n.py [--strict]

检查范围：
  · src/ 下所有 .cs / .xaml 的中文字符串与属性值；
  · Core/Resources/*.json 中会上屏的 title / description / displayName；
  · tools/i18n-runtime-samples.json 中的运行时拼接样例（同一份文件也供 C# 单测使用）。

覆盖判定（与 Localizer 的三级匹配对应）：
  · exact       —— 整句命中译文表；
  · template    —— 插值模板整句命中；
  · fragment    —— 仅靠短语片段替换，且替换后不再残留汉字；
  · partial     —— 有片段命中，但替换后仍有汉字（严格模式失败）；
  · gap         —— 完全没有对应译文（严格模式失败）。
另外校验：译文值不得为空或含汉字、模板正则可编译、占位符不越界、
运行时样例的实际替换结果不含汉字。源文件或 JSON 读取失败会直接终止，
不会因为「没读到」而误报覆盖。
"""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
from collections import defaultdict

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "src")
TABLE = os.path.join(SRC, "ComfyUiRocmLauncher.Core", "Localization", "StringsEnglish.json")
SAMPLES = os.path.join(ROOT, "tools", "i18n-runtime-samples.json")

# 这三个文件的中文是 LLM 提示词 / 导出到 .ps1 的脚本内容，不会上屏，翻译无意义
EXCLUDED_SUFFIXES = (
    os.path.join("Core", "Ai", "ComfyUiDiagnosis.cs"),
    os.path.join("Services", "Ps1ScriptBuilder.cs"),
    os.path.join("AiDiagnostics", "AiRequest.cs"),
    # 拆分后的 LLM 功能性提示词与技能文本拼接（不改变模型行为，不参与 UI 翻译）
    os.path.join("AiLogDiagnostics", "Diagnosis", "DiagnosisProfile.cs"),
    os.path.join("AiPromptComposer", "Prompts", "MetaPrompts.cs"),
    os.path.join("AiAgent.Core", "Agents", "AgentSpec.cs"),
    # 提示词合成元指令与技能清单校验文案（发给模型的输入 / 内部错误，不上屏）
    os.path.join("AiPromptComposer", "Pipeline", "PromptComposerPipeline.cs"),
    os.path.join("AiPromptComposer", "Skills", "SkillCatalog.cs"),
)

# QQ 机器人领域目录里的中文是发给 QQ 用户的消息正文与领域日志（如「帮助」指令名），不是启动器 UI 文案
EXCLUDED_DIR_PARTS = (
    os.path.join("Core", "QqBot"),
)

# 数据驱动资源：分组名、参数说明、轮子显示名都是上屏 UI 文案
DATA_DIR = os.path.join(SRC, "ComfyUiRocmLauncher.Core", "Resources")
DATA_FILES = ("cli-args.json", "gpu-templates.json", "wheel-catalog.json", "gpu-arch-map.json")
DATA_FIELDS = {"title", "description", "displayName"}  # comment 是内部注释，不上屏

CJK = re.compile("[\u4e00-\u9fff]")
STR = re.compile(r'"([^"]*)"')
ATTR = re.compile(r'="([^"]*)"')
INTERPOLATION = re.compile(r"(?<!\$)\{[^{}]+\}")
PLACEHOLDER = re.compile(r"\{(\d+)\}")
ESCAPES = {
    "\\n": "\n",
    "\\r": "\r",
    "\\t": "\t",
    '\\"': '"',
    "\\\\": "\\",
}
SENTENCE_MARKS = set("，。：；、,：（(")


def unescape(text: str) -> str:
    """把源码字面量里的 C# 转义序列还原为运行时字符串。"""
    out = []
    i = 0
    while i < len(text):
        if text[i] == "\\" and i + 1 < len(text):
            pair = text[i : i + 2]
            if pair in ESCAPES:
                out.append(ESCAPES[pair])
                i += 2
                continue
        out.append(text[i])
        i += 1
    return "".join(out)


def read_text(path: str) -> str:
    try:
        with open(path, encoding="utf-8-sig") as f:
            return f.read()
    except OSError as exc:
        raise SystemExit(f"无法读取源文件，覆盖率无法判定: {path} ({exc})") from exc


def load_json(path: str):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, json.JSONDecodeError) as exc:
        raise SystemExit(f"无法读取 JSON，覆盖率无法判定: {path} ({exc})") from exc


def collect() -> dict[str, list[str]]:
    result: dict[str, list[str]] = defaultdict(list)
    for dirpath, dirnames, filenames in os.walk(SRC):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for filename in filenames:
            if not filename.endswith((".cs", ".xaml")):
                continue
            path = os.path.join(dirpath, filename)
            rel = os.path.relpath(path, ROOT)
            if any(rel.endswith(s) for s in EXCLUDED_SUFFIXES):
                continue
            if any((part + os.sep) in rel for part in EXCLUDED_DIR_PARTS):
                continue
            source = read_text(path)
            source = re.sub(r"<!--[\s\S]*?-->", "", source)
            pattern = ATTR if filename.endswith(".xaml") else STR
            for line in source.splitlines():
                if line.strip().startswith(("//", "/*", "*")):
                    continue
                for match in pattern.finditer(line):
                    value = match.group(1)
                    if not CJK.search(value):
                        continue
                    # 内嵌引号/方法调用把插值串切碎的片段不是独立文案，
                    # 其真实运行时值由 i18n-runtime-samples.json 校验
                    if "{(" in value or ")}" in value or "{string.Join(" in value:
                        continue
                    result[value].append(rel)
    return result


def collect_data() -> dict[str, list[str]]:
    """提取 Resources/*.json 里会显示在界面上的中文字段值。"""
    result: dict[str, list[str]] = defaultdict(list)
    for name in DATA_FILES:
        path = os.path.join(DATA_DIR, name)
        if not os.path.exists(path):
            continue
        rel = os.path.relpath(path, ROOT)
        obj = load_json(path)

        def walk(node, key=""):
            if isinstance(node, dict):
                for k, v in node.items():
                    walk(v, k)
            elif isinstance(node, list):
                for v in node:
                    walk(v, key)
            elif isinstance(node, str) and key in DATA_FIELDS and CJK.search(node):
                result[node].append(rel)

        walk(obj)
    return result


def all_sources() -> dict[str, list[str]]:
    merged: dict[str, list[str]] = defaultdict(list)
    for mapping in (collect(), collect_data()):
        for text, files in mapping.items():
            merged[text].extend(files)
    return merged


def sample(text: str) -> str:
    """构造插值串的运行时样例：替换插值、还原转义。"""
    return unescape(INTERPOLATION.sub("SAMPLE", text))


def is_sentence(key: str) -> bool:
    return len(key) > 12 and any(c in SENTENCE_MARKS for c in key)


def looks_like_path(text: str) -> bool:
    return len(text) >= 2 and (
        text[1] == ":" or text.startswith("\\\\") or text.startswith("//")
    )


def normalize(pattern: str) -> str:
    """与 Localizer.NormalizePattern 一致：源码转义 → 运行时换行。"""
    slash = chr(92)
    for letter in ("n", "r", "t"):
        pattern = pattern.replace(slash + slash + letter, slash + letter)
    return pattern


def replace_fragments(text: str, fragments: list[tuple[str, str]]) -> str:
    result = text
    for key, value in fragments:
        if key in result:
            result = result.replace(key, value)
    return result


def template_output(match: re.Match, value: str, exact: dict[str, str], exact_runtime: dict[str, str]) -> str:
    """与 Localizer 一致：捕获组若整句命中译文表也翻译，否则原样保留。"""
    def substitute(m: re.Match) -> str:
        captured = match.group(int(m.group(1)) + 1)
        return exact_runtime.get(captured, exact.get(captured, captured))

    return PLACEHOLDER.sub(substitute, value)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--strict", action="store_true", help="存在任何未完整翻译或结构错误时返回非零")
    args = parser.parse_args()

    table = load_json(TABLE)
    exact: dict[str, str] = table.get("exact", {})
    templates: list[dict[str, str]] = table.get("templates", [])
    runtime_samples = load_json(SAMPLES)
    if not isinstance(runtime_samples, list) or not runtime_samples or not all(
        isinstance(s, str) and s for s in runtime_samples
    ):
        raise SystemExit(f"运行时样例文件必须是非空字符串数组: {SAMPLES}")

    exact_runtime = {unescape(k): unescape(v) for k, v in exact.items()}

    bad_exact = []
    for key, value in exact.items():
        if not key or not value or CJK.search(unescape(value)):
            bad_exact.append(key)

    compiled: list[tuple[re.Pattern, str]] = []
    bad_patterns = []
    bad_values = []
    bad_placeholders = []
    unused_placeholders = 0
    duplicates = 0
    seen_patterns = set()
    for item in templates:
        pattern = item.get("pattern", "")
        value = unescape(item.get("value", ""))
        if not pattern or not value:
            bad_values.append(pattern)
            continue
        if pattern in seen_patterns:
            duplicates += 1
            continue
        seen_patterns.add(pattern)
        try:
            rx = re.compile(normalize(pattern))
        except re.error as exc:
            bad_patterns.append((pattern, str(exc)))
            continue
        if CJK.search(value):
            bad_values.append(pattern)
        used = {int(n) for n in PLACEHOLDER.findall(value)}
        valid = set(range(rx.groups))
        if not used <= valid:
            bad_placeholders.append(pattern)
        if used != valid:
            unused_placeholders += 1
        compiled.append((rx, value))

    # 与 Localizer 一致：字面量越多越具体的模板优先，避免宽泛的「(.+?) 项」抢先截获
    compiled.sort(key=lambda item: len(item[0].pattern.replace("(.+?)", "")), reverse=True)

    # 与 Localizer 的片段筛选一致：短、含中文、不是整句，按长度降序
    fragments = sorted(
        (
            (k, v)
            for k, v in exact_runtime.items()
            if 2 <= len(k) <= 24 and CJK.search(k) and not is_sentence(k)
        ),
        key=lambda kv: len(kv[0]),
        reverse=True,
    )

    def classify(text: str, candidate: str | None = None) -> tuple[str, str]:
        if text in exact or text in exact_runtime:
            return "exact", exact_runtime.get(text, exact.get(text, text))
        for rx, value in compiled:
            for subject in (candidate, text):
                if subject is None:
                    continue
                match = rx.fullmatch(subject)
                if match:
                    return "template", template_output(match, value, exact, exact_runtime)
        if looks_like_path(text):
            return "gap", text
        translated = replace_fragments(text, fragments)
        if translated == text:
            return "gap", text
        return ("fragment" if not CJK.search(translated) else "partial"), translated

    data_count = len(collect_data())
    counts: dict[str, int] = defaultdict(int)
    failures: list[tuple[str, str, str]] = []
    for source_text, files in all_sources().items():
        runtime = unescape(source_text)
        candidate = sample(source_text) if INTERPOLATION.search(source_text) else None
        kind, translated = classify(runtime, candidate)
        counts[kind] += 1
        if kind in ("gap", "partial"):
            failures.append((kind, source_text[:110], files[0]))

    total = sum(counts.values())
    covered = counts["exact"] + counts["template"] + counts["fragment"]
    print("=== i18n 覆盖率报告（SRS v3.6 §12.5）===")
    print(f"译文表: exact {len(exact)} 条 / templates {len(templates)} 条（去重后 {len(compiled)} 条可编译，重复 {duplicates} 条）")
    print(f"源码 + 数据文件中文文案: {total} 条（其中数据文件 {data_count} 条）")
    print(f"  精确命中          : {counts['exact']}")
    print(f"  插值模板命中      : {counts['template']}")
    print(f"  片段替换后全英文  : {counts['fragment']}")
    print(f"  片段替换仍有汉字  : {counts['partial']}")
    print(f"  完全没有译文      : {counts['gap']}")
    if total:
        print(f"  完整翻译覆盖率    : {covered / total * 100:.1f}%")

    if bad_exact:
        print(f"\n译文值为空或仍含汉字的 exact 条目 {len(bad_exact)} 条:")
        for key in bad_exact[:10]:
            print(f"  {key[:100]}")
    if bad_patterns:
        print(f"\n无法编译的模板 {len(bad_patterns)} 条:")
        for pattern, err in bad_patterns[:10]:
            print(f"  {pattern[:80]}  -> {err}")
    if bad_values:
        print(f"\n译文为空或仍含汉字的模板 {len(bad_values)} 条:")
        for pattern in bad_values[:10]:
            print(f"  {pattern[:100]}")
    if bad_placeholders:
        print(f"\n占位符越界的模板 {len(bad_placeholders)} 条:")
        for pattern in bad_placeholders[:10]:
            print(f"  {pattern[:100]}")
    if unused_placeholders:
        print(f"\n提示：有 {unused_placeholders} 条模板未使用全部捕获组（允许，建议人工复核语序）。")
    if failures:
        print("\n未完整翻译（最多 40 条）:")
        for kind, text, file in failures[:40]:
            print(f"  [{kind}] [{file}] {text}")

    sample_failures = []
    for value in runtime_samples:
        kind, translated = classify(value)
        if kind in ("gap", "partial") or CJK.search(translated):
            sample_failures.append((value, kind, translated))
    print(f"\n运行时样例: {len(runtime_samples) - len(sample_failures)}/{len(runtime_samples)} 已完整翻译")
    for value, kind, translated in sample_failures:
        print(f"  [{kind}] {value} => {translated}")

    print()
    print("提示：未完整翻译的文案会保持中文或中英混排（Localizer 回退），不会抛异常。")
    structural_errors = bad_exact or bad_patterns or bad_values or bad_placeholders
    if args.strict:
        print("严格模式: " + ("通过" if not (failures or sample_failures or structural_errors) else "失败"))
    return 1 if args.strict and (failures or sample_failures or structural_errors) else 0


if __name__ == "__main__":
    sys.exit(main())
