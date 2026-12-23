# -*- coding: utf-8 -*-
"""小考「云中继」：跨网络把手机拍的答卷转交给电脑端。

背景：小考照片默认走局域网直传（手机 → 电脑，最快、零云端存储）。
但手机用 4G、或不在同一 WiFi 时，手机根本连不到电脑。中继的做法：

1. 电脑端开始接收时调用 `POST /relay/open` 注册一个 12 小时有效的一次性 key，
   并上传名册快照（班级/学生/页数）；
2. 手机扫「外网二维码」打开 `/r/<key>`（页面在下一步接），把照片传到
   `POST /relay/<key>/ingest`，只暂存在本服务；
3. 电脑端每 3 秒 `GET /relay/<key>/pull` 取回，按原有 `/ingest` 入库，
   再 `POST /relay/<key>/ack` 确认，服务端立即删除图片。

约束：单文件 15MB、单场次 500 张、12 小时过期；每次请求顺手清理过期目录。
"""

from __future__ import annotations

import email
import json
import os
import re
import secrets
import shutil
import threading
import time
import traceback

import features.auth

_LOCK = threading.Lock()
_TTL_SEC = 12 * 3600
_MAX_FILE = 15 * 1024 * 1024
_MAX_ITEMS = 500
_MAX_PULL = 4          # 一次最多回传几张（避免单次响应过大）
_MAX_ATTEMPTS = 5      # 同一张最多重发几次（电脑端确认失败时）

_KEY_RE = re.compile(r"^[A-Za-z0-9_-]{16,64}$")
_CODE_RE = re.compile(r"^[A-Za-z0-9_-]{4,16}$")
# 只接受「私网 IPv4 + 端口」的局域网地址，避免被当成任意跳转
_LAN_RE = re.compile(
    r"^http://(10\.\d{1,3}\.\d{1,3}\.\d{1,3}"
    r"|192\.168\.\d{1,3}\.\d{1,3}"
    r"|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3}):\d{1,5}(?:/[^\s\"'<>]*)?$"
)


def _client_ip(h) -> str:
    """取真实客户端 IP：nginx 会追加 X-Forwarded-For，取最后一段（前面可被伪造）。"""
    xff = str(h.headers.get("X-Forwarded-For") or "").strip()
    ip = xff.split(",")[-1].strip() if xff else ""
    if not ip:
        try:
            ip = str(h.client_address[0] or "")
        except Exception:
            ip = ""
    return ip.replace("::ffff:", "")


def _norm_ip(ip: str) -> str:
    return str(ip or "").strip().replace("::ffff:", "")


def _valid_lan(v) -> str:
    s = str(v or "").strip()[:300]
    return s if _LAN_RE.match(s) else ""


def _max_rate() -> int:
    """每个中继 key 每分钟最多收几张（防脚本刷；默认 60）。"""
    try:
        return max(1, int(os.environ.get("YUN_RELAY_RATE") or 60))
    except Exception:
        return 60


def _icp() -> str:
    """备案号：优先环境变量 YUN_ICP，其次 /opt/yunxiang/icp.txt（改号不必动 systemd）。"""
    v = str(os.environ.get("YUN_ICP") or "").strip()
    if v:
        return v
    try:
        with open("/opt/yunxiang/icp.txt", encoding="utf-8") as f:
            return f.read().strip()
    except Exception:
        return ""


# ── 存储 ────────────────────────────────────────────────────────────

def _root() -> str:
    d = os.environ.get("YUN_RELAY_DIR") or "/opt/yunxiang/relay"
    os.makedirs(d, exist_ok=True)
    return d


def _key_dir(key: str) -> str:
    k = str(key or "").strip()
    if not _KEY_RE.match(k):
        return ""
    return os.path.join(_root(), k)


def _state_path(key: str) -> str:
    d = _key_dir(key)
    return os.path.join(d, "state.json") if d else ""


def _read_state(key: str) -> dict | None:
    p = _state_path(key)
    if not p:
        return None
    try:
        with open(p, "r", encoding="utf-8") as f:
            st = json.load(f)
        if float(st.get("expires_at") or 0) < time.time():
            return None
        return st
    except Exception:
        return None


def _write_state(key: str, st: dict) -> None:
    d = _key_dir(key)
    os.makedirs(os.path.join(d, "meta"), exist_ok=True)
    os.makedirs(os.path.join(d, "data"), exist_ok=True)
    p = os.path.join(d, "state.json")
    tmp = p + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(st, f, ensure_ascii=False)
    os.replace(tmp, p)


def _rm_tree(p: str) -> None:
    try:
        shutil.rmtree(p, ignore_errors=True)
    except Exception:
        pass


def _sweep() -> None:
    """清理过期目录（顺手调用，不需要定时任务）。"""
    root = _root()
    now = time.time()
    try:
        for name in os.listdir(root):
            p = os.path.join(root, name)
            if not os.path.isdir(p):
                continue
            try:
                if now - os.path.getmtime(p) > _TTL_SEC:
                    _rm_tree(p)
            except Exception:
                pass
    except Exception:
        pass


def _teacher_ok(h, q) -> bool:
    tok = h._bearer_token(q)
    if not tok:
        return False
    try:
        return bool(features.auth.campus_auth_info(h.server.db_path, tok).get("ok"))
    except Exception:
        return False


def _parse_multipart(ct: str, raw: bytes) -> tuple[dict, bytes, str]:
    """解析 multipart/form-data；非 multipart 时把整个 body 当作文件（便于 curl 自测）。"""
    fields: dict[str, str] = {}
    if "multipart/form-data" not in str(ct or "").lower():
        return fields, raw, ""
    filename = ""
    file_bytes = b""
    try:
        msg = email.message_from_bytes(
            f"Content-Type: {ct}\r\n\r\n".encode("utf-8", "ignore") + raw
        )
        for mp in msg.walk():
            if mp.is_multipart():
                continue
            cd = str(mp.get("Content-Disposition", "") or "")
            name = ""
            for seg in cd.split(";"):
                seg = seg.strip()
                if seg.startswith("name="):
                    name = seg[5:].strip().strip('"').strip("'")
                elif seg.startswith("filename="):
                    filename = seg[9:].strip().strip('"').strip("'")
            payload = mp.get_payload(decode=True) or b""
            if name == "file" or filename:
                file_bytes = payload
            elif name:
                fields[name] = payload.decode("utf-8", "replace").strip()
    except Exception:
        traceback.print_exc()
    return fields, file_bytes, filename


# ── 处理函数 ────────────────────────────────────────────────────────

def open_relay(h, q, payload) -> None:
    if not _teacher_ok(h, q):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    snap = payload.get("snapshot") if isinstance(payload, dict) else None
    if not isinstance(snap, dict):
        h._send_json(400, {"ok": False, "error": "missing_snapshot"})
        return
    _sweep()
    key = secrets.token_urlsafe(24)
    now = time.time()
    lan = _valid_lan(payload.get("lan"))
    code = secrets.token_urlsafe(5) if lan else ""
    st = {
        "key": key,
        "created": now,
        "expires_at": now + _TTL_SEC,
        "snapshot": snap,
        "items": {},
        "lan": lan,
        "code": code,
        "pc_ip": _client_ip(h) if lan else "",
    }
    with _LOCK:
        _write_state(key, st)
    res = {
        "ok": True,
        "key": key,
        "expires_at": int(st["expires_at"]),
        "path": f"/api/r/{key}",
        "api": f"/api/relay/{key}",
    }
    if code:
        res["link"] = f"/s/{code}"
    h._send_json(200, res)


def state_public(h, key: str) -> None:
    st = _read_state(key)
    if not st:
        h._send_json(404, {"ok": False, "error": "relay_not_found"})
        return
    items = {}
    for iid, it in (st.get("items") or {}).items():
        items[iid] = {
            "kind": it.get("kind") or "file",
            "page_no": it.get("page_no") or 1,
            "student_no": it.get("student_no") or "",
            "student_name": it.get("student_name") or "",
            "class_id": it.get("class_id") or "",
            "accepted": bool(it.get("accepted")),
            "seq": int(it.get("seq") or 0),
            "error": it.get("error") or "",
            "at": it.get("created") or 0,
        }
    h._send_json(200, {
        "ok": True,
        "snapshot": st.get("snapshot") or {},
        "items": items,
        "expires_at": int(st.get("expires_at") or 0),
    })


def ingest(h, key: str) -> None:
    st = _read_state(key)
    if not st:
        h._send_json(410, {"ok": False, "error": "relay_not_found"})
        return
    raw = getattr(h, "_raw_body", b"") or b""
    ct = str(h.headers.get("Content-Type") or "")
    fields, data, _fn = _parse_multipart(ct, raw)
    kind = "file"
    if not data:
        # 课件助手「手机打字 → 电脑输入框」：没有文件时把 text 字段存成纯文本条目（kind=text）
        text = str(fields.get("text") or "").replace("\r\n", "\n").strip()
        if text:
            data = text[:4000].encode("utf-8")
            kind = "text"
    if not data:
        h._send_json(400, {"ok": False, "error": "missing_file"})
        return
    if len(data) > _MAX_FILE:
        h._send_json(413, {"ok": False, "error": "file_too_large"})
        return
    try:
        page_no = int(str(fields.get("page_no") or "1"))
    except Exception:
        page_no = 1
    with _LOCK:
        st = _read_state(key)
        if not st:
            h._send_json(410, {"ok": False, "error": "relay_not_found"})
            return
        items = st.setdefault("items", {})
        if len(items) >= _MAX_ITEMS:
            h._send_json(429, {"ok": False, "error": "too_many_items"})
            return
        now = time.time()
        hits = [float(t) for t in (st.get("hits") or []) if now - float(t) < 60]
        if len(hits) >= _max_rate():
            h._send_json(429, {"ok": False, "error": "too_fast"})
            return
        hits.append(now)
        st["hits"] = hits
        iid = secrets.token_hex(8)
        d = _key_dir(key)
        os.makedirs(os.path.join(d, "meta"), exist_ok=True)
        os.makedirs(os.path.join(d, "data"), exist_ok=True)
        with open(os.path.join(d, "data", iid + ".bin"), "wb") as f:
            f.write(data)
        items[iid] = {
            "id": iid,
            "created": time.time(),
            "kind": kind,
            "student_no": str(fields.get("student_no") or "").strip(),
            "student_name": str(fields.get("student_name") or "").strip(),
            "class_id": str(fields.get("class_id") or "").strip(),
            "class_name": str(fields.get("class_name") or "").strip(),
            "page_no": page_no,
            "client_id": str(fields.get("client_id") or "").strip(),
            "stack_id": str(fields.get("stack_id") or "").strip(),
            "quad": str(fields.get("quad") or "").strip(),
            "bytes": len(data),
            "attempts": 0,
            "accepted": False,
            "seq": 0,
            "error": "",
        }
        _write_state(key, st)
    h._send_json(200, {"ok": True, "id": iid})


def pull(h, q, key: str) -> None:
    if not _teacher_ok(h, q):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    try:
        limit = int(str((q.get("limit") or ["4"])[0]))
    except Exception:
        limit = _MAX_PULL
    limit = max(1, min(_MAX_PULL, limit))
    out = []
    with _LOCK:
        st = _read_state(key)
        if not st:
            h._send_json(404, {"ok": False, "error": "relay_not_found"})
            return
        d = _key_dir(key)
        for iid, it in list((st.get("items") or {}).items()):
            if it.get("accepted") or it.get("error"):
                continue
            if int(it.get("attempts") or 0) >= _MAX_ATTEMPTS:
                continue
            try:
                with open(os.path.join(d, "data", iid + ".bin"), "rb") as f:
                    data = f.read()
            except Exception:
                continue
            if not data:
                continue
            import base64

            out.append({
                "id": iid,
                "kind": it.get("kind") or "file",
                "student_no": it.get("student_no") or "",
                "student_name": it.get("student_name") or "",
                "class_id": it.get("class_id") or "",
                "class_name": it.get("class_name") or "",
                "page_no": int(it.get("page_no") or 1),
                "client_id": it.get("client_id") or "",
                "stack_id": it.get("stack_id") or "",
                "quad": it.get("quad") or "",
                "data_b64": base64.b64encode(data).decode("ascii"),
            })
            it["attempts"] = int(it.get("attempts") or 0) + 1
            if len(out) >= limit:
                break
        if out:
            _write_state(key, st)
    h._send_json(200, {"ok": True, "items": out})


def ack(h, q, payload, key: str) -> None:
    if not _teacher_ok(h, q):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    results = payload.get("results") if isinstance(payload, dict) else None
    if not isinstance(results, list):
        h._send_json(400, {"ok": False, "error": "missing_results"})
        return
    removed = 0
    with _LOCK:
        st = _read_state(key)
        if not st:
            h._send_json(404, {"ok": False, "error": "relay_not_found"})
            return
        d = _key_dir(key)
        items = st.get("items") or {}
        for r in results:
            if not isinstance(r, dict):
                continue
            iid = str(r.get("id") or "")
            it = items.get(iid)
            if not it:
                continue
            try:
                seq = int(r.get("seq") or 0)
            except Exception:
                seq = 0
            if seq > 0:
                it["accepted"] = True
                it["seq"] = seq
                it["error"] = ""
                try:
                    os.remove(os.path.join(d, "data", iid + ".bin"))
                    removed += 1
                except Exception:
                    pass
            else:
                it["error"] = str(r.get("error") or "电脑端接收失败")[:300]
                try:
                    os.remove(os.path.join(d, "data", iid + ".bin"))
                    removed += 1
                except Exception:
                    pass
        _write_state(key, st)
    h._send_json(200, {"ok": True, "removed": removed})


def close_relay(h, q, key: str) -> None:
    if not _teacher_ok(h, q):
        h._send_json(403, {"ok": False, "error": "forbidden"})
        return
    d = _key_dir(key)
    with _LOCK:
        if d:
            _rm_tree(d)
    h._send_json(200, {"ok": True})


# ── 一张码：/s/<code> 自动分流（同网走局域网，跨网走中继）───────────

def _find_by_code(code: str):
    root = _root()
    try:
        for name in os.listdir(root):
            p = os.path.join(root, name, "state.json")
            if not os.path.isfile(p):
                continue
            st = _read_state(name)
            if st and str(st.get("code") or "") == code:
                return name, st
    except Exception:
        pass
    return "", None


def _redirect(h, location: str) -> None:
    h.send_response(302)
    h.send_header("Location", location)
    h.send_header("Cache-Control", "no-store")
    h.send_header("Content-Length", "0")
    h.end_headers()


def _attr(s: str) -> str:
    return (str(s or "").replace("&", "&amp;").replace('"', "&quot;")
            .replace("<", "&lt;").replace(">", "&gt;"))


_SMART_PAGE = """<!doctype html>
<html lang="zh-CN"><head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="theme-color" content="#0b1220">
<title>Nova 拍照上传</title>
<style>
body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#0b1220;color:#dbe4f5;
font:15px/1.65 -apple-system,BlinkMacSystemFont,"PingFang SC","Microsoft YaHei",sans-serif}
.box{max-width:440px;padding:26px;text-align:center}
.t{font-size:17px;font-weight:650;margin-bottom:8px}
.m{color:#8ea0bd;font-size:13px;margin-top:10px}
a{color:#93c5fd}
</style></head><body>
<div class="box">
  <div class="t">正在打开教室直连…</div>
  <div class="m">手机与电脑在同一个 WiFi，走局域网最快，照片不经过云端。</div>
  <div class="m">一直打不开（访客网络、别的网段、或防火墙拦了）？<a href="__RELAY__">点这里改用外网传输</a>。</div>
</div>
<div id="go" data-lan="__LAN__" hidden></div>
<script>location.replace(document.getElementById("go").dataset.lan);</script>
</body></html>"""


def smart(h, code: str) -> None:
    if not _CODE_RE.match(code):
        h._send_text(404, "链接无效或已过期，请让老师重新生成二维码。", "text/plain; charset=utf-8")
        return
    key, st = _find_by_code(code)
    if not st:
        h._send_text(404, "这个二维码已过期（或电脑端已停止接收），请让老师重新生成。", "text/plain; charset=utf-8")
        return
    relay_url = "/api/r/" + key
    lan = str(st.get("lan") or "")
    same = bool(lan) and _norm_ip(_client_ip(h)) == _norm_ip(st.get("pc_ip") or "")
    if same:
        page = _SMART_PAGE.replace("__LAN__", _attr(lan)).replace("__RELAY__", _attr(relay_url))
        h._send_text(200, page, "text/html; charset=utf-8")
    else:
        _redirect(h, relay_url)


# ── 路由 ────────────────────────────────────────────────────────────
_RE_STATE = re.compile(r"^/relay/([A-Za-z0-9_-]{16,64})/state$")
_RE_INGEST = re.compile(r"^/relay/([A-Za-z0-9_-]{16,64})/ingest$")
_RE_PULL = re.compile(r"^/relay/([A-Za-z0-9_-]{16,64})/pull$")
_RE_ACK = re.compile(r"^/relay/([A-Za-z0-9_-]{16,64})/ack$")
_RE_CLOSE = re.compile(r"^/relay/([A-Za-z0-9_-]{16,64})/close$")


_LESSON_PAGE = r"""<!doctype html>
<html lang="zh-CN"><head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="theme-color" content="#1d4ed8">
<title>__TITLE__</title>
<style>
:root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--pri:#1d4ed8;--ok:#0b7a45;--bad:#b91c1c;--soft:#eef2f9}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0;padding:0}
body{background:var(--bg);color:var(--fg);font:15px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB","Microsoft YaHei",sans-serif}
.wrap{max-width:680px;margin:0 auto;padding:14px 14px calc(24px + env(safe-area-inset-bottom))}
.hd{padding:6px 4px 14px}
.hd h1{font-size:20px;margin:0;font-weight:700}
.hd .sub{font-size:12.5px;color:var(--muted);margin-top:4px}
.card{background:var(--card);border:1px solid var(--line);border-radius:16px;padding:16px;margin-bottom:12px}
.big{display:flex;align-items:center;justify-content:center;gap:10px;width:100%;padding:18px;border:0;border-radius:14px;background:var(--pri);color:#fff;font-size:19px;font-weight:700;font-family:inherit}
.big.ghost{background:var(--soft);color:var(--pri);font-size:16px;padding:14px;margin-top:10px}
.tip{background:#eef4ff;color:#1e40af;font-size:12.5px;padding:11px 13px;border-radius:11px;line-height:1.6;margin-top:12px}
.msg{font-size:13.5px;padding:11px 13px;border-radius:11px;margin-top:12px;line-height:1.55}
.msg.err{background:#fdecec;color:var(--bad)}
.msg.ok{background:#e9f7ef;color:var(--ok)}
.msg.info{background:#eef4ff;color:#1e40af}
.pv{margin-top:14px;border:1px solid var(--line);border-radius:12px;overflow:hidden;background:var(--soft)}
.pv img{display:block;width:100%;max-height:52vh;object-fit:contain;background:#fff}
.lbl{font-size:13.5px;font-weight:650;color:#334155}
.seg{display:flex;gap:8px;margin-top:8px}
.seg button{flex:1;padding:12px;border:1px solid var(--line);border-radius:11px;background:#fbfcfe;font-size:16px;font-weight:600;font-family:inherit;color:#334155}
.txt{width:100%;min-height:88px;margin-top:10px;padding:12px;border:1px solid var(--line);border-radius:11px;font-size:16px;font-family:inherit;background:#fbfcfe;color:var(--fg);resize:vertical}
.foot{color:var(--muted);font-size:11.5px;text-align:center;padding:10px 6px;line-height:1.7}
</style></head><body>
<div class="wrap">
  <div class="hd"><h1>__H1__</h1><div class="sub">__SUB__</div></div>
  <div class="card">
    <button class="big" id="shoot">📷 拍照或选图</button>
    <button class="big ghost" id="again" style="display:none">换一张</button>
    <div class="msg info" id="msg">点上面的按钮，只拍题目部分，尽量拍正、拍清楚。</div>
    <div class="pv" id="pv" style="display:none"><img id="img" alt="预览"></div>
    <div class="tip">🔒 照片只在服务器暂存，电脑端接收后立即删除。电脑需要保持 Nova 打开。</div>
  </div>
  __TEXT_CARD__
  <div class="foot">__FOOT__</div>
</div>
<input id="file" type="file" accept="image/*" style="display:none">
<script>
(function(){
  "use strict";
  var KEY="__KEY__", API="/api/relay/"+KEY;
  var fileEl=document.getElementById("file");
  var msg=document.getElementById("msg");
  var pv=document.getElementById("pv");
  var img=document.getElementById("img");
  var again=document.getElementById("again");
  var busy=false, lastId="";
  function say(t,k){ msg.textContent=t; msg.className="msg "+(k||"info"); }
  document.getElementById("shoot").onclick=function(){ if(!busy) fileEl.click(); };
  again.onclick=function(){ if(!busy) fileEl.click(); };
  fileEl.onchange=function(){
    var f=fileEl.files&&fileEl.files[0];
    if(!f) return;
    img.src=URL.createObjectURL(f);
    pv.style.display="block";
    again.style.display="block";
    upload(f);
  };
  function upload(f){
    if(/heic|heif/i.test(f.type||"")||/\.hei[cf]$/i.test(f.name||"")){
      say("HEIC 格式电脑无法解码，请把手机相机格式改为「兼容性最佳 / JPEG」","err");
      busy=false; fileEl.value=""; return;
    }
    busy=true;
    say("正在上传到云端…","info");
    var fd=new FormData();
    fd.append("file",f,f.name||"question.jpg");
    fetch(API+"/ingest",{method:"POST",body:fd}).then(function(r){
      return r.json().catch(function(){ return {ok:false,error:"服务器返回异常（HTTP "+r.status+"）"}; });
    }).then(function(j){
      if(j&&j.ok){ lastId=j.id||""; say("已传到云端，等待电脑接收…","info"); wait(); }
      else { say("上传失败："+((j&&j.error)||"未知错误"),"err"); busy=false; fileEl.value=""; }
    }).catch(function(e){
      say("连不上服务器："+e.message,"err");
      busy=false; fileEl.value="";
    });
  }
  function wait(){
    if(!lastId) return;
    setTimeout(function(){
      fetch(API+"/state").then(function(r){ return r.json(); }).then(function(j){
        if(j&&j.ok&&j.items){
          var it=j.items[lastId];
          if(it&&it.accepted){
            say("电脑已收到，请回电脑核对题干。","ok");
            busy=false; fileEl.value="";
            return;
          }
        }
        wait();
      }).catch(function(){ wait(); });
    },2000);
  }
  // ── 手机打字 → 电脑助手输入框（跨网走中继，和拍照同一个 key；仅助手拍照页启用）──
  (function(){
    var txtEl=document.getElementById("txt");
    if(!txtEl) return;
    var txtMsg=document.getElementById("txtMsg"), sendBtn=document.getElementById("sendTxt"), txtBusy=false;
    function sayTxt(t,k){ txtMsg.textContent=t; txtMsg.className="msg "+(k||"info"); txtMsg.style.display="block"; }
    function waitText(id){
      if(!id) return;
      setTimeout(function(){
        fetch(API+"/state",{cache:"no-store"}).then(function(r){return r.json();}).then(function(j){
          var it=j&&j.ok&&j.items&&j.items[id];
          if(it&&it.accepted){ txtEl.value=""; sayTxt("已填进电脑上的助手输入框，去电脑上点发送","ok"); return; }
          if(it&&it.error){ sayTxt("电脑端未收到："+it.error,"err"); return; }
          waitText(id);
        }).catch(function(){ waitText(id); });
      },1500);
    }
    sendBtn.onclick=function(){
      var t=(txtEl.value||"").trim();
      if(!t){ sayTxt("先打几个字再发","err"); return; }
      if(txtBusy) return;
      txtBusy=true; sendBtn.disabled=true; sayTxt("正在发送…","info");
      var fd=new FormData(); fd.append("text", t);
      fetch(API+"/ingest",{method:"POST",body:fd}).then(function(r){
        return r.json().catch(function(){ return {ok:false,error:"服务器返回异常（HTTP "+r.status+"）"}; });
      }).then(function(j){
        if(j&&j.ok){ sayTxt("已传到云端，等待电脑接收…","info"); waitText(j.id||""); }
        else { sayTxt("发送失败："+((j&&j.error)||"未知错误"),"err"); }
      }).catch(function(e){ sayTxt("连不上服务器："+e.message,"err"); })
        .then(function(){ txtBusy=false; sendBtn.disabled=false; });
    };
    document.getElementById("clearTxt").onclick=function(){ txtEl.value=""; txtEl.focus(); };
  })();
})();
</script>
</body></html>"""


_AGENT_RELAY_TEXT_CARD = """
  <div class="card">
    <div class="lbl">手机打字 → 电脑输入框</div>
    <textarea id="txt" class="txt" placeholder="用手机输入法打字，点「发送到电脑」；文字会直接填进助手输入框"></textarea>
    <div class="seg">
      <button type="button" id="sendTxt" style="background:var(--pri);border-color:var(--pri);color:#fff">发送到电脑</button>
      <button type="button" id="clearTxt">清空</button>
    </div>
    <div class="msg info" id="txtMsg" style="display:none"></div>
    <div class="tip">🔒 文字只在服务器暂存，电脑端接收后立即删除；电脑需要保持 Nova 打开。</div>
  </div>
"""


def _render_lesson_relay_page(key: str) -> str:
    page = _LESSON_PAGE
    page = page.replace("__TITLE__", "Nova 拍题（外网）")
    page = page.replace("__H1__", "Nova 拍题")
    page = page.replace("__SUB__", "照片先传到校园服务器，电脑取走后立即删除")
    page = page.replace("__FOOT__", "Nova · 讲题拍题 · __ICP__")
    page = page.replace("__TEXT_CARD__", "")
    return page.replace("__KEY__", key).replace("__ICP__", _icp())


def _render_agent_relay_page(key: str) -> str:
    page = _LESSON_PAGE
    page = page.replace("__TITLE__", "Nova 助手拍照")
    page = page.replace("__H1__", "Nova 助手拍照")
    page = page.replace("__SUB__", "拍下题目或作答，传回电脑后自动加到对话输入框；也可以打一段字发送到电脑")
    page = page.replace("__FOOT__", "Nova · 助手拍照 · __ICP__")
    page = page.replace("__TEXT_CARD__", _AGENT_RELAY_TEXT_CARD)
    return page.replace("__KEY__", key).replace("__ICP__", _icp())



_PAGE_HTML = """<!doctype html>
<html lang="zh-CN"><head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<meta name="theme-color" content="#1d4ed8">
<title>Nova 拍照上传（外网）</title>
<style>
:root{--bg:#f2f4f8;--card:#fff;--fg:#18202f;--muted:#6b7280;--line:#e5e8ef;--pri:#1d4ed8;--pri2:#3b82f6;--ok:#0b7a45;--bad:#b91c1c;--soft:#eef2f9;--warn:#9a5b00}
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html{-webkit-text-size-adjust:100%;text-size-adjust:100%}
body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.55 -apple-system,BlinkMacSystemFont,"PingFang SC","Hiragino Sans GB","Microsoft YaHei",sans-serif;overscroll-behavior-y:contain}
button{touch-action:manipulation}
.wrap{max-width:680px;margin:0 auto;padding:10px 12px calc(20px + env(safe-area-inset-bottom))}
.hd{display:flex;gap:8px;align-items:flex-start;justify-content:space-between;padding:6px 4px 10px}
.hd h1{font-size:17px;margin:0}
.hd .sub{font-size:12.5px;color:var(--muted);margin-top:2px}
.badge{font-size:11px;font-weight:700;color:#1e40af;background:#e0ebff;border-radius:999px;padding:4px 9px;white-space:nowrap}
.card{background:var(--card);border:1px solid var(--line);border-radius:14px;padding:13px;margin-bottom:10px}
.card h2{font-size:13.5px;margin:0 0 10px;color:#334155}
.tabs{display:flex;gap:6px;flex-wrap:wrap;margin-bottom:9px}
.tabs button{border:1px solid var(--line);background:#fbfcfe;padding:6px 12px;border-radius:999px;font-size:13px;font-weight:600;color:#334155;font-family:inherit}
.tabs button.on{border-color:var(--pri2);background:#eef4ff;color:var(--pri)}
input.search{width:100%;padding:10px 12px;border:1px solid var(--line);border-radius:10px;font-size:16px;font-family:inherit;background:#fbfcfe;margin-bottom:9px}
.stu{display:grid;grid-template-columns:repeat(3,1fr);gap:7px}
.stu button{border:1px solid var(--line);background:#fbfcfe;padding:8px 10px;border-radius:10px;font-size:13px;font-weight:600;color:#334155;font-family:inherit;overflow:hidden;display:flex;flex-direction:column;align-items:flex-start;gap:3px;text-align:left}
.stu button .no{color:var(--muted);font-weight:500;font-size:12px}
.stu button .nm{max-width:100%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.stu button.done{border-color:#bfe3cd;background:#f1faf5}
.stu button.done .nm{color:var(--ok)}
.stu button.part{border-color:#f0c27a;background:#fff8eb}
.who{display:flex;align-items:center;gap:10px}
.who .nm{flex:1;font-size:17px;font-weight:700;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.who button{border:1px solid var(--line);background:var(--soft);color:var(--pri);border-radius:999px;padding:6px 12px;font-size:13px;font-weight:600;font-family:inherit}
.bar{height:5px;border-radius:999px;background:var(--soft);overflow:hidden;margin:9px 0 11px}
.bar i{display:block;height:100%;background:var(--pri2);transition:width .2s}
.btn{display:block;width:100%;padding:12px;border:0;border-radius:11px;background:var(--pri);color:#fff;font-size:16px;font-weight:650;font-family:inherit;margin:2px 0 10px}
.btn[disabled]{opacity:.5}
.pg{display:flex;align-items:center;gap:10px;padding:9px 0;border-bottom:1px dashed var(--line)}
.pg:last-child{border-bottom:0}
.pg .t{flex:1;min-width:0}
.pg .nm{font-size:14px;font-weight:600}
.pg .st{font-size:12.5px;color:var(--muted);margin-top:1px}
.pg .st.ok{color:var(--ok)} .pg .st.bad{color:var(--bad)} .pg .st.warn{color:var(--warn)}
.pg .ops button{border:0;border-radius:9px;background:var(--pri);color:#fff;font-size:13.5px;font-weight:600;font-family:inherit;padding:8px 13px}
.pg .ops button.ghost{background:var(--soft);color:var(--pri);font-weight:500}
.thumb{width:52px;height:52px;border-radius:9px;object-fit:cover;background:var(--soft);flex:none}
.tip{background:#eef4ff;color:#1e40af;font-size:12.5px;padding:10px 12px;border-radius:10px;line-height:1.5;margin-bottom:10px}
.msg{font-size:13.5px;padding:10px 12px;border-radius:10px;margin-bottom:10px}
.msg.err{background:#fdecec;color:var(--bad)} .msg.ok{background:#e9f7ef;color:var(--ok)} .msg.info{background:#eef4ff;color:#1e40af}
.foot{color:var(--muted);font-size:11.5px;text-align:center;padding:8px 6px;line-height:1.7}
</style></head><body>
<div class="wrap">
  <div class="hd"><div><h1 id="title">拍照上传</h1><div class="sub" id="sub">正在连接…</div></div><div class="badge">外网中继</div></div>
  <div id="msg"></div>
  <div class="card" id="pick">
    <div class="tabs" id="tabs"></div>
    <input class="search" id="q" placeholder="搜索学号或姓名" autocomplete="off">
    <div class="stu" id="stu"></div>
  </div>
  <div class="card" id="shoot" style="display:none">
    <div class="who"><button onclick="back()">‹ 换人</button><div class="nm" id="who"></div></div>
    <div style="font-size:12.5px;color:var(--muted);margin:2px 0 10px" id="whoSub"></div>
    <div class="bar"><i id="bar" style="width:0"></i></div>
    <div id="pages"></div>
  </div>
  <div class="card"><div class="tip">照片只在本站暂存，电脑端接收后立即删除。电脑需要保持 Nova 打开；若长时间收不到，请让老师在电脑上打开小考窗口。</div></div>
  <span id="icp" hidden>__ICP__</span>
  <div class="foot" id="foot"></div>
</div>
<input type="file" id="file" accept="image/*" capture="environment" style="display:none">
<script>
var KEY="__KEY__", API="/api/relay/"+KEY;
var S={snap:null,items:{},cls:0,sel:null,page:0,uploading:false,pct:0,msg:"",msgKind:"info",expires:0};
var fileEl=document.getElementById("file"), pendingPage=1;

function esc(s){return String(s==null?"":s).replace(/[&<>"']/g,function(c){return {"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c];});}
function keyOf(cid,no,name,page){return (cid||"")+"|"+(no||"")+"|"+(name||"")+"|"+page;}
function itemMap(){var m={};(S.items||[]).forEach(function(it){m[keyOf(it.class_id,it.student_no,it.student_name,it.page_no)]=it;});return m;}
function students(){var c=(S.snap&&S.snap.classes)||[];return (c[S.cls]||{}).students||[];}
function pages(){return Math.max(1,parseInt((S.snap&&S.snap.pages)||1,10)||1);}
function labels(){var l=(S.snap&&S.snap.labels)||[];var out=[];for(var i=1;i<=pages();i++){out.push(l[i-1]||("第"+i+"页"));}return out;}
function curClass(){return ((S.snap&&S.snap.classes)||[])[S.cls]||{id:"",name:""};}
function statesOf(no,name){var m=itemMap(),cid=curClass().id||"",out={};for(var p=1;p<=pages();p++){out[p]=m[keyOf(cid,no,name,p)]||null;}return out;}

function render(){
  var snap=S.snap||{};
  document.getElementById("title").textContent=snap.name||"拍照上传";
  document.getElementById("sub").textContent=(curClass().name?curClass().name+" · ":"")+"共 "+students().length+" 人 · 每人 "+pages()+" 页";
  var m=document.getElementById("msg");
  if(!S.msg){m.innerHTML="";}else{m.innerHTML='<div class="msg '+S.msgKind+'">'+esc(S.msg)+'</div>';}
  var tabs=document.getElementById("tabs"),cs=(snap.classes||[]);
  tabs.innerHTML=cs.length>1?cs.map(function(c,i){return '<button class="'+(i===S.cls?"on":"")+'" onclick="pickClass('+i+')">'+esc(c.name)+'</button>';}).join(""):"";
  document.getElementById("pick").style.display=S.sel?"none":"block";
  document.getElementById("shoot").style.display=S.sel?"block":"none";
  if(!S.sel){
    var q=(document.getElementById("q").value||"").trim().toLowerCase();
    if(!students().length){
      document.getElementById("stu").innerHTML='<div style="color:#6b7280;font-size:13px;grid-column:1/-1">这场考试没有名册（或采用顺序拍），外网中继用不了，请让老师用教室 WiFi 的二维码。</div>';
      return;
    }
    document.getElementById("stu").innerHTML=students().filter(function(s){
      return !q||String(s.no||"").toLowerCase().indexOf(q)>=0||String(s.name||"").toLowerCase().indexOf(q)>=0;
    }).map(function(s,i){
      var st=statesOf(s.no,s.name),done=0,pend=0;
      for(var p in st){if(st[p]&&st[p].accepted)done++;else if(st[p])pend++;}
      var cls=done>=pages()?"done":(done||pend?"part":"");
      return '<button class="'+cls+'" onclick="pickStu('+i+')"><span class="no">'+esc(s.no||"")+'</span>'+
        '<span class="nm">'+esc(s.name||"")+'</span><span class="no">'+done+'/'+pages()+'</span></button>';
    }).join("")||'<div style="color:#6b7280;font-size:13px;grid-column:1/-1">没有匹配的学生</div>';
    return;
  }
  var s=S.sel,st=statesOf(s.no,s.name),labs=labels();
  document.getElementById("who").textContent=(s.no? s.no+" ":"")+s.name;
  document.getElementById("whoSub").textContent=curClass().name||"";
  document.getElementById("bar").style.width=(S.uploading?S.pct:0)+"%";
  document.getElementById("pages").innerHTML=labs.map(function(lab,i){
    var p=i+1,it=st[p],txt,cls="",ops="";
    if(S.uploading&&pendingPage===p){txt="上传中 "+(S.pct||0)+"%";ops='<button disabled>上传中</button>';}
    else if(!it){txt="未拍";ops='<button onclick="shoot('+p+')">拍照</button>';}
    else if(it.error){txt="电脑端接收失败："+it.error;cls="bad";ops='<button onclick="shoot('+p+')">重拍</button>';}
    else if(it.accepted){txt="已入库 #"+it.seq;cls="ok";ops='<button class="ghost" onclick="shoot('+p+')">重拍</button>';}
    else {txt="已传到云端，等待电脑接收…";cls="warn";ops='<button class="ghost" onclick="shoot('+p+')">重拍</button>';}
    return '<div class="pg"><div class="t"><div class="nm">'+esc(lab)+'</div><div class="st '+cls+'">'+esc(txt)+'</div></div><div class="ops">'+ops+'</div></div>';
  }).join("");
}

function pickClass(i){S.cls=i;S.sel=null;render();}
function pickStu(i){S.sel=students()[i];render();}
function back(){S.sel=null;S.msg="";render();}
function shoot(p){pendingPage=p;S.msg="";fileEl.value="";fileEl.click();}

function compress(file){
  return new Promise(function(resolve){
    try{
      if(!file||!/^image\\//i.test(file.type||"image/")||file.size<900*1024){resolve(file);return;}
      var url=URL.createObjectURL(file),img=new Image(),done=false;
      function fin(f){if(done)return;done=true;try{URL.revokeObjectURL(url);}catch(e){}resolve(f||file);}
      img.onload=function(){
        try{
          var nw=img.naturalWidth||img.width,nh=img.naturalHeight||img.height;
          var k=Math.min(1,2000/Math.max(nw,nh));
          if(k>0.98&&file.size<2.2*1024*1024){fin(file);return;}
          var w=Math.round(nw*k),h=Math.round(nh*k),cv=document.createElement("canvas");
          cv.width=w;cv.height=h;var cx=cv.getContext("2d");
          cx.fillStyle="#fff";cx.fillRect(0,0,w,h);cx.drawImage(img,0,0,w,h);
          cv.toBlob(function(b){fin(b&&b.size<file.size?new File([b],"page.jpg",{type:"image/jpeg"}):file);},"image/jpeg",0.85);
        }catch(e){fin(file);}
      };
      img.onerror=function(){fin(file);};
      setTimeout(function(){fin(file);},10000);
      img.src=url;
    }catch(e){resolve(file);}
  });
}

function post(fd){
  return new Promise(function(resolve,reject){
    var xhr=new XMLHttpRequest();
    xhr.open("POST",API+"/ingest",true);
    xhr.timeout=120000;
    xhr.upload.onprogress=function(e){if(e.lengthComputable){S.pct=Math.round(e.loaded/(e.total||1)*100);render();}};
    xhr.onload=function(){var j=null;try{j=JSON.parse(xhr.responseText);}catch(e){}
      if(xhr.status>=200&&xhr.status<300&&j&&j.ok)resolve(j);else reject({status:xhr.status,body:j});};
    xhr.onerror=function(){reject({status:0});};
    xhr.ontimeout=function(){reject({status:0});};
    xhr.send(fd);
  });
}

fileEl.onchange=function(){
  var f=fileEl.files&&fileEl.files[0];if(!f||!S.sel)return;
  var p=pendingPage, s=S.sel, cid=curClass().id||"", cname=curClass().name||"";
  S.uploading=true;S.pct=0;S.msg="正在压缩并上传…";S.msgKind="info";render();
  compress(f).then(function(cf){
    var fd=new FormData();
    fd.append("file",cf,cf.name||"page.jpg");
    fd.append("student_no",s.no||"");fd.append("student_name",s.name||"");
    fd.append("class_id",cid);fd.append("class_name",cname);
    fd.append("page_no",String(p));
    fd.append("client_id","r"+Date.now().toString(36)+Math.random().toString(36).slice(2,8));
    return post(fd);
  }).then(function(){
    S.uploading=false;S.pct=0;S.msg="第"+p+"页已传到云端，电脑会在几秒内接收";S.msgKind="ok";
    return refresh();
  }).catch(function(err){
    S.uploading=false;S.pct=0;
    S.msg=(err&&err.status===410)?"中继已过期，请让老师重新生成外网二维码":
          ((err&&err.status===429)?"上传太频繁，请等十几秒再拍":
          ((err&&err.status===413)?"照片太大，请重拍或换一张":"上传失败（网络不稳定），请重试"));
    S.msgKind="err";render();
  });
};

function refresh(){
  return fetch(API+"/state",{cache:"no-store"}).then(function(r){return r.json();}).then(function(j){
    if(!j||!j.ok){S.msg="中继已过期";S.msgKind="err";render();return;}
    S.snap=j.snapshot||{};S.expires=j.expires_at||0;
    S.items=[];for(var id in (j.items||{})){var it=j.items[id];it.id=id;S.items.push(it);}
    // 当前学生仍在名册里就保持选中
    if(S.sel){var found=students().filter(function(s){return s.no===S.sel.no&&s.name===S.sel.name;})[0];S.sel=found||null;}
    render();
  }).catch(function(){});
}

refresh();
setInterval(function(){if(!document.hidden)refresh();},4000);

(function foot(){
  var box=document.getElementById("foot"); if(!box) return;
  var ua=navigator.userAgent||"", wx=ua.indexOf("MicroMessenger")>=0;
  var icp=document.getElementById("icp");  // 由服务端注入，未配置备案号时为空
  box.innerHTML="Nova 校园服务 · 照片仅中转，电脑取回后云端立即删除"+
    (wx?"<br><b>在微信里若拍照没反应或上传不动，点右上角 ··· → 在浏览器打开</b>":"")+
    (icp&&icp.textContent?"<br><a href=\\"https://beian.miit.gov.cn/\\" target=\\"_blank\\" rel=\\"noreferrer\\" style=\\"color:inherit\\">"+icp.textContent+"</a>":"");
})();
</script></body></html>"""


def handle_relay_get(h, q, path: str) -> bool:
    if path.startswith("/s/"):
        smart(h, path[len("/s/"):].strip("/"))
        return True
    if path.startswith("/r/"):
        key = path[len("/r/"):].strip("/")
        if not _KEY_RE.match(key):
            h._send_text(404, "二维码无效或已过期，请让老师重新生成。", "text/plain; charset=utf-8")
            return True
        if _read_state(key) is None:
            h._send_text(404, "这个外网二维码已过期（或电脑端已停止接收），请让老师重新生成。", "text/plain; charset=utf-8")
            return True
        st = _read_state(key) or {}
        snap = st.get("snapshot") or {}
        snap_kind = str(snap.get("kind") or "")
        if snap_kind == "lesson":
            page = _render_lesson_relay_page(key)
        elif snap_kind == "agentphoto":
            page = _render_agent_relay_page(key)
        else:
            page = _PAGE_HTML.replace("__KEY__", key).replace("__ICP__", _icp())
        h._send_text(200, page, "text/html; charset=utf-8")
        return True
    m = _RE_STATE.match(path)
    if m:
        state_public(h, m.group(1))
        return True
    m = _RE_PULL.match(path)
    if m:
        pull(h, q, m.group(1))
        return True
    return False


def handle_relay_post(h, q, payload, path: str) -> bool:
    if path == "/relay/open":
        open_relay(h, q, payload)
        return True
    m = _RE_INGEST.match(path)
    if m:
        ingest(h, m.group(1))
        return True
    m = _RE_ACK.match(path)
    if m:
        ack(h, q, payload, m.group(1))
        return True
    m = _RE_CLOSE.match(path)
    if m:
        close_relay(h, q, m.group(1))
        return True
    return False
