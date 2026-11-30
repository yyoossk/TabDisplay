#!/usr/bin/env python3
"""
translations/*.txt から、タブレットの strings.xml と PC の lang/*.json を作る。

  [a] … タブレット（Android）の文言    [p] … PC の文言
  key=文言（改行は \\n と書く）

訳していない鍵は英語が出る。%1$s・{0} などの置き場所が英語とちがうと、知らせて飛ばす。
使い方: python3 translations/build.py
"""
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
RES = os.path.join(ROOT, "android", "app", "src", "main", "res")
PCLANG = os.path.join(ROOT, "pc", "TabDisplay", "lang")
# 言葉 → Android の values フォルダー
QUAL = {"zh-CN": "zh-rCN", "zh-TW": "zh-rTW", "ko": "ko", "es": "es", "fr": "fr", "de": "de", "pt": "pt", "ru": "ru", "it": "it"}


def english():
    s = open(os.path.join(RES, "values", "strings.xml"), encoding="utf-8").read()
    a = {m.group(1): m.group(2) for m in re.finditer(r'<string name="([^"]+)"[^>]*>(.*?)</string>', s, re.S)}
    p = open(os.path.join(ROOT, "pc", "TabDisplay", "L.cs"), encoding="utf-8").read()
    en = p[p.index("Dictionary<string, string> En"):]
    pc = {}
    for m in re.finditer(r'\["([^"]+)"\] =\s*("(?:[^"\\]|\\.)*"(?:\s*\+\s*"(?:[^"\\]|\\.)*")*)', en):
        parts = re.findall(r'"((?:[^"\\]|\\.)*)"', m.group(2))
        pc[m.group(1)] = json.loads('"' + "".join(parts) + '"')
    return a, pc


def marks(s):
    return sorted(re.findall(r"%\d\$[sd]|%%|\{\d\}", s))


def esc_xml(v):
    v = v.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
    v = v.replace("\\", "\\\\").replace("\\\\n", "\\n")
    v = v.replace("'", "\\'").replace('"', '\\"')
    if v.startswith("@") or v.startswith("?"):
        v = "\\" + v
    return v


def main():
    a_en, p_en = english()
    problems = 0
    for name in sorted(os.listdir(os.path.dirname(os.path.abspath(__file__)))):
        if not name.endswith(".txt"):
            continue
        code = name[:-4]
        sec = None
        a, p = {}, {}
        for line in open(os.path.join(os.path.dirname(os.path.abspath(__file__)), name), encoding="utf-8"):
            line = line.rstrip("\n")
            if not line.strip() or line.startswith("#"):
                continue
            if line in ("[a]", "[p]"):
                sec = line[1]
                continue
            if "=" not in line:
                continue
            k, v = line.split("=", 1)
            (a if sec == "a" else p)[k.strip()] = v.strip()
        # 置き場所（%1$s など）の確かめ
        for d, src, where in ((a, a_en, "a"), (p, p_en, "p")):
            for k in list(d):
                if k not in src:
                    print(f"{code}: [{where}] {k} は英語にない鍵", file=sys.stderr)
                    del d[k]
                    problems += 1
                    continue
                en_v = src[k].replace("\\'", "'").replace('\\"', '"')
                if marks(en_v) != marks(d[k]):
                    print(f"{code}: [{where}] {k} の置き場所がちがう {marks(en_v)} {marks(d[k])}", file=sys.stderr)
                    del d[k]
                    problems += 1
        # タブレット
        folder = os.path.join(RES, "values-" + QUAL[code])
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, "strings.xml"), "w", encoding="utf-8") as f:
            f.write('<?xml version="1.0" encoding="utf-8"?>\n<!-- translations/%s.txt から作ったもの（直接は書きかえない） -->\n<resources>\n' % name)
            for k, v in a.items():
                f.write('    <string name="%s">%s</string>\n' % (k, esc_xml(v)))
            f.write("</resources>\n")
        # PC
        os.makedirs(PCLANG, exist_ok=True)
        with open(os.path.join(PCLANG, code + ".json"), "w", encoding="utf-8") as f:
            json.dump({k: v.replace("\\n", "\n") for k, v in p.items()}, f, ensure_ascii=False, indent=0)
        print(f"{code}: tablet {len(a)}/{len(a_en)}  PC {len(p)}/{len(p_en)}")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
