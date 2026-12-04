"""创建 GitHub Release 并上传发布产物（InputPlus.exe）。

凭据来自 Windows 凭据管理器（git push 时已在用），无需额外授权。

用法：
    python tools/publish-release.py dist\\1.7.99\\InputPlus.exe dist\\1.7.99\\release-notes.md

不设 CLP_TAG 也能跑：版本从 exe 同目录的 manifest.json 读（tools/release.ps1 一定会生成）。
release 名字不设 CLP_NAME 时用 "Input Plus <tag>"。

⚠ 这里**不许**再有占位默认值。以前是 `os.environ.get("CLP_TAG", "v1.0.1")`，
   忘了设环境变量就会把新产物静默传进一个同名的老 Release —— 2026-12-04 就这样把
   v1.7.99 的 exe 传进了 v1.0.1 那一条（脚本自己还打印了 "create release: 201"）。
   找不到版本时现在直接中止，宁可发不出去，也不要发到错的地方。
"""
import ctypes
import ctypes.wintypes as w
import json
import os
import sys
import time
import urllib.error
import urllib.request
import uuid

API = "https://api.github.com/repos/QQQOrange/Input-Plus"
TAG = os.environ.get("CLP_TAG", "")
NAME = os.environ.get("CLP_NAME", "")


def version_from_manifest(exe_path):
    """从 exe 同目录的 manifest.json 读版本号（release.ps1 的产物，一定有）。

    读不到就返回空串 —— 调用方据此中止，不要拿任何占位符顶上。
    """
    path = os.path.join(os.path.dirname(os.path.abspath(exe_path)), "manifest.json")
    try:
        with open(path, encoding="utf-8") as f:
            return str(json.load(f).get("version", "")).strip()
    except (OSError, ValueError):
        return ""


class CREDENTIAL(ctypes.Structure):
    _fields_ = [
        ("Flags", w.DWORD), ("Type", w.DWORD), ("TargetName", w.LPWSTR),
        ("Comment", w.LPWSTR), ("LastWritten", w.FILETIME),
        ("CredentialBlobSize", w.DWORD),
        ("CredentialBlob", ctypes.POINTER(ctypes.c_byte)),
        ("Persist", w.DWORD), ("AttributeCount", w.DWORD),
        ("Attributes", ctypes.c_void_p), ("TargetAlias", w.LPWSTR),
        ("UserName", w.LPWSTR),
    ]


def read_token():
    advapi = ctypes.WinDLL("advapi32", use_last_error=True)
    advapi.CredReadW.argtypes = [w.LPCWSTR, w.DWORD, w.DWORD, ctypes.POINTER(ctypes.POINTER(CREDENTIAL))]
    p = ctypes.POINTER(CREDENTIAL)()
    if not advapi.CredReadW("git:https://github.com", 1, 0, ctypes.byref(p)):
        raise RuntimeError("读不到 git 凭据")
    c = p.contents
    token = ctypes.string_at(c.CredentialBlob, c.CredentialBlobSize).decode("utf-16-le")
    advapi.CredFree(p)
    return token


def main():
    global TAG, NAME
    exe = sys.argv[1]
    notes_path = sys.argv[2]

    if not TAG:
        version = version_from_manifest(exe)
        if not version:
            print("没有 CLP_TAG，exe 旁边也没有可读的 manifest.json —— 不知道该发哪个版本，中止。")
            print("用法：python tools/publish-release.py dist\\<版本>\\InputPlus.exe dist\\<版本>\\release-notes.md")
            return 2
        TAG = "v" + version
    if not NAME:
        NAME = "Input Plus " + TAG
    # 打出来，好让"发到哪一条"这件事在日志里留下证据
    print("target: tag=%s name=%r" % (TAG, NAME))

    token = read_token()
    hdr = {
        "Authorization": "Bearer " + token,
        "User-Agent": "InputPlus-Release",
        "Accept": "application/vnd.github+json",
    }

    def call(url, method="GET", data=None, extra=None, raw=None, ctype=None):
        h = dict(hdr)
        if extra:
            h.update(extra)
        body = raw if raw is not None else (json.dumps(data).encode() if data is not None else None)
        req = urllib.request.Request(url, data=body, headers=h, method=method)
        # 大文件（Win7 自包含形态约 140 MB）180 秒不够：按"至少 400 KB/s"给足时间，
        # 否则传到一半就 write timeout。上传本身仍是单次 POST。
        budget = 180
        if body is not None:
            budget = max(180, int(len(body) / (400 * 1024)) + 60)
        try:
            with urllib.request.urlopen(req, timeout=budget) as r:
                content = r.read()
                return r.status, (json.loads(content or b"{}") if ctype is None else content)
        except urllib.error.HTTPError as e:
            return e.code, e.read().decode("utf-8", "ignore")[:500]

    # 1) 已存在就直接用，否则创建
    st, rel = call(API + "/releases/tags/" + TAG)
    if st == 200 and isinstance(rel, dict):
        print("release already exists: id=%s tag=%s name=%r" % (rel["id"], rel.get("tag_name"), rel.get("name")))
    else:
        notes = open(notes_path, encoding="utf-8").read()
        st, rel = call(API + "/releases", method="POST", data={
            "tag_name": TAG,
            "name": NAME,
            "body": notes,
            "draft": False,
            "prerelease": False,
        })
        print("create release:", st)
        if st not in (200, 201):
            print("FAILED:", rel)
            return 1

    rid = rel["id"]
    upload_url = rel["upload_url"].split("{")[0]

    # 2) 删除同名旧资产（便于重复发布）
    st, assets = call(API + f"/releases/{rid}/assets")
    if isinstance(assets, list):
        for a in assets:
            if a["name"] == os.path.basename(exe):
                call(API + f"/releases/assets/{a['id']}", method="DELETE")
                print("removed old asset", a["id"])

    # 3) 上传
    data = open(exe, "rb").read()
    name = os.path.basename(exe)

    # 大文件（Win7 自包含形态 ~140MB）传一半被重置是常态：GitHub 前面有代理，
    # 偶发 ConnectionReset / SSL EOF。重试几次即可，不要让人重新跑一遍。
    last = None
    for attempt in range(1, 5):
        try:
            st, out = call(
                upload_url + "?name=" + name,
                method="POST",
                raw=data,
                extra={"Content-Type": "application/octet-stream",
                       "Content-Length": str(len(data))},
            )
            if st in (200, 201):
                break
            last = (st, out)
            print("attempt", attempt, "failed:", st)
        except Exception as e:          # 网络异常种类很多，统一重试
            last = (0, str(e))
            print("attempt", attempt, "error:", e)
        time.sleep(5 * attempt)
    else:
        print("FAILED after retries:", last)
        return 1

    # 走到这里说明某次尝试拿到了 200/201
    if isinstance(out, dict) and out.get("state") == "uploaded":
        print("asset url:", out.get("browser_download_url"))
        print("asset size:", out.get("size"))
        return 0

    print("upload status:", st)
    print("FAILED:", out)
    return 1


if __name__ == "__main__":
    sys.exit(main())
