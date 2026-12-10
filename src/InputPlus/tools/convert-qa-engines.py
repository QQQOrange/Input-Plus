# -*- coding: utf-8 -*-
"""把 Quick Achieve 的 ui/data/engines.json 转成 Input-Plus 用的精简格式。

只做形状转换，不做筛选：777 条、27 个分类、toolbar 7 条一条不丢。
输出写到 src/InputPlus/Assets/bar-engines.json。

用法：python tools/convert-qa-engines.py
"""
import json
import os
import sys

SRC = r"D:/Local AI/git/Quick Achieve 源代码/ui/data/engines.json"
DST = r"D:/Local AI/git/Input-Plus源代码/src/InputPlus/Assets/bar-engines.json"


def main() -> int:
    with open(SRC, encoding="utf-8") as f:
        src = json.load(f)

    out = {
        "version": 1,
        # toolbar 只存**名字**：条目本身按名字去 categories 里取，避免同一份数据两处不同步。
        "toolbar": [e["name"] for e in src.get("toolbar", [])],
        "categories": [],
    }

    total = 0
    for cat in src.get("categories", []):
        title = cat.get("title", "")
        items = []
        for e in cat.get("engines", []):
            item = {
                "name": e.get("name", ""),
                "url": e.get("url", ""),
                "kind": e.get("kind", "search"),
                "iconFile": e.get("iconFile", ""),
                "inset": float(e.get("inset", 1) or 1),
                # 分类冗余进每一条：横条/设置页按分类分组时要它，不能只靠外层数组下标。
                "category": title,
                # 原始 iconify 地址：图标文件缺失时还能在线取一次（v1 未用，先留着不重转）。
                "rawIconUrl": e.get("icon", ""),
            }
            # hotkey 类没有 url，真正的键位在 hotkey 字段里 —— 不留下来就等于把 26 条变哑巴。
            if e.get("hotkey"):
                item["hotkey"] = e["hotkey"]
            # 别名（拼音/英文/俗称）暂时不用，但留着免得以后又得重转一次。
            if e.get("alias"):
                item["alias"] = e["alias"]
            items.append(item)
            total += 1
        out["categories"].append({"title": title, "items": items})

    os.makedirs(os.path.dirname(DST), exist_ok=True)
    with open(DST, "w", encoding="utf-8", newline="\n") as f:
        json.dump(out, f, ensure_ascii=False, separators=(",", ":"))

    size = os.path.getsize(DST)
    print("写入:", DST)
    print("字节:", size)
    print("分类:", len(out["categories"]))
    print("条目:", total)
    print("toolbar:", len(out["toolbar"]))

    # 自检（转换脚本自己先验一遍，省得到 C# 里才发现）
    assert total == 777, f"条目数应为 777，实际 {total}"
    assert len(out["categories"]) == 27, f"分类应为 27，实际 {len(out['categories'])}"
    assert len(out["toolbar"]) == 7, f"toolbar 应为 7，实际 {len(out['toolbar'])}"
    for cat in out["categories"]:
        for it in cat["items"]:
            if it["kind"] == "search":
                assert "%s" in it["url"], f"search 型缺 %s：{it['name']}"
    names = {it["name"] for cat in out["categories"] for it in cat["items"]}
    missing = [n for n in out["toolbar"] if n not in names]
    assert not missing, f"toolbar 里有名字在分类中找不到：{missing}"
    print("转换自检通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
