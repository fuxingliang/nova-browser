/* Nova 校园管理台 · 前端（零依赖）
   结构：常量/工具 → 基础组件（toast/modal/drawer/table）→ 路由 → 页面 → 动作 → 启动
   原则：每个页面只做三件事：渲染骨架、拉数据、把数据交给表格。 */
"use strict";
(function(){
const API = "/api/admin";
const LS_TOKEN = "nova_admin_token", LS_THEME = "nova_admin_theme", LS_ORG = "nova_admin_org";

const S = {
  token: localStorage.getItem(LS_TOKEN) || "",
  me: null,
  org: "",
  orgs: [],
  users: [],
  ulist: new Map(),
  codes: [],
  tables: {},
  seq: 0,
  alerts: 0,
};

/* ============================ 工具 ============================ */
const $ = id => document.getElementById(id);
const esc = v => String(v == null ? "" : v).replace(/[&<>"']/g, c => ({ "&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;" }[c]));
const num = v => (typeof v === "number" ? v : Number(v) || 0);

function parseAt(s){
  if(!s) return NaN;
  const v = String(s).trim();
  if(/^\d{4}-\d{2}-\d{2}$/.test(v)) return Date.parse(v + "T00:00:00Z");
  let iso = v.replace(" ", "T");
  if(/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?$/.test(iso)) iso += "Z";
  return Date.parse(iso);
}
function fmt(s){
  const t = parseAt(s);
  if(isNaN(t)) return s ? String(s).slice(0, 19).replace("T", " ") : "—";
  const p = new Intl.DateTimeFormat("zh-CN", {
    timeZone: "Asia/Shanghai", hourCycle: "h23",
    year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit"
  }).formatToParts(new Date(t)).reduce((a, x) => (a[x.type] = x.value, a), {});
  return `${p.year}-${p.month}-${p.day} ${p.hour}:${p.minute}`;
}
function fmtDay(s){ const t = parseAt(s); if(isNaN(t)) return "—"; const d = new Date(t); const p = new Intl.DateTimeFormat("zh-CN",{timeZone:"Asia/Shanghai",year:"numeric",month:"2-digit",day:"2-digit"}).formatToParts(d).reduce((a,x)=>(a[x.type]=x.value,a),{}); return `${p.year}-${p.month}-${p.day}`; }
function rel(s){
  const t = parseAt(s); if(isNaN(t)) return "—";
  const d = Date.now() - t;
  if(d < 60e3) return "刚刚";
  if(d < 3600e3) return Math.floor(d / 60e3) + " 分钟前";
  if(d < 86400e3) return Math.floor(d / 3600e3) + " 小时前";
  if(d < 7 * 86400e3) return Math.floor(d / 86400e3) + " 天前";
  return fmtDay(t);
}
function monthDay(t){ const d = new Date(t); return `${String(d.getMonth()+1).padStart(2,"0")}-${String(d.getDate()).padStart(2,"0")}`; }
function money(n){ return num(n).toFixed(0); }

/* ============================ 图标 ============================ */
const IC = {
  home:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M3 10.4 12 3l9 7.4"/><path d="M5.5 9.4V21h13V9.4"/><path d="M10 21v-6h4v6"/></svg>',
  school:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M3 9.8 12 4l9 5.8"/><path d="M5 9.8V20h14V9.8"/><path d="M9.5 20v-5.5h5V20"/><path d="M8 12.5h1M15 12.5h1"/></svg>',
  key:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="8" cy="15.5" r="3.6"/><path d="m10.6 12.9 7.6-7.6"/><path d="m15.4 6.3 2.3 2.3"/><path d="m17.7 4 2.3 2.3"/></svg>',
  users:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="9" cy="8" r="3.2"/><path d="M3 20c0-3.3 2.7-6 6-6s6 2.7 6 6"/><path d="M16 5.6a3 3 0 0 1 0 5.6"/><path d="M18.4 14.8c1.6.9 2.6 2.6 2.6 4.7"/></svg>',
  shield:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3 5 6v5.4c0 4.3 2.9 8 7 9.1 4.1-1.1 7-4.8 7-9.1V6z"/><path d="m9.2 12 2 2 3.7-3.9"/></svg>',
  gear:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M12 2.5v2.2M12 19.3v2.2M4.2 4.2l1.6 1.6M18.2 18.2l1.6 1.6M2.5 12h2.2M19.3 12h2.2M4.2 19.8l1.6-1.6M18.2 5.8l1.6-1.6"/></svg>',
  check:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round"><path d="m4.5 12.5 5 5 10-11"/></svg>',
  warn:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3.6 21 19.5H3z"/><path d="M12 9v4.5"/><path d="M12 16.6h.01"/></svg>',
  info:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="8.6"/><path d="M12 11v5.4"/><path d="M12 7.8h.01"/></svg>',
  copy:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><rect x="8.5" y="8.5" width="11" height="11" rx="2.2"/><path d="M15.5 8.5V6.2A1.7 1.7 0 0 0 13.8 4.5H6.2A1.7 1.7 0 0 0 4.5 6.2v7.6a1.7 1.7 0 0 0 1.7 1.7h2.3"/></svg>',
  x:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round"><path d="m6 6 12 12M18 6 6 18"/></svg>',
  plus:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round"><path d="M12 5v14M5 12h14"/></svg>',
  more:'<svg viewBox="0 0 24 24" fill="currentColor"><circle cx="5.5" cy="12" r="1.7"/><circle cx="12" cy="12" r="1.7"/><circle cx="18.5" cy="12" r="1.7"/></svg>',
  arrow:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="M9 5.5 15.5 12 9 18.5"/></svg>',
  download:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M12 4v10.5"/><path d="m7.5 10.5 4.5 4.5 4.5-4.5"/><path d="M4.5 19.5h15"/></svg>',
  search:'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"><circle cx="11" cy="11" r="6.4"/><path d="m16 16 4 4"/></svg>',
};
const ic = n => IC[n] || "";

/* ============================ 请求 ============================ */
const ERR = {
  invalid_credentials:"账号或密码错误",
  not_admin:"该账号不是管理员",
  account_disabled:"账号已被停用",
  forbidden:"无权限（可能超出你的管理范围）",
  org_exists:"学校编码已存在",
  org_not_found:"学校不存在",
  feature_not_found:"功能不存在",
  code_not_found:"授权码不存在",
  user_not_found:"用户不存在",
  weak_password:"密码强度不足（8-64 位，需含字母和数字）",
  weak_password_admin:"密码长度需为 6-64 位",
  invalid_phone:"手机号格式不正确",
  invalid_role:"角色不合法",
  missing_org:"缺少学校",
  missing_fields:"请填写完整",
  missing_params:"缺少参数",
  invalid_type:"授权码类型不合法",
  invalid_status:"状态不合法",
  invalid_expire_at:"到期时间格式不正确",
  missing_password:"请填写当前密码和新密码",
  invalid_old_password:"当前密码不正确",
  same_password:"新密码不能与当前密码相同",
  root_use_admin_account:"当前用的是服务器超管口令，没有可修改的密码；请用个人管理员账号登录",
  invalid_token:"登录已失效，请重新登录",
  invalid_code:"重置码不正确或已失效",
  code_expired:"重置码已过期，请重新生成",
  too_many_attempts:"错误次数过多，该重置码已锁定，请重新生成",
  missing_code:"请填写重置码",
  invalid_user_no:"用户编号不正确",
  missing_name:"请填写姓名",
  invalid_name:"姓名不合法（1-30 个字符）",
  invalid_teaching:"任教信息不合法（请从固定年级/科目中选择）",
  unauthorized:"登录已失效，请重新登录",
  server_error:"服务器异常，请稍后重试",
  network:"网络不通，请检查网络后重试",
};
const errText = e => ERR[e] || e || "未知错误";

async function api(path, opts){
  opts = opts || {};
  const headers = { "Content-Type": "application/json" };
  if(S.token) headers["Authorization"] = "Bearer " + S.token;
  let url = API + path;
  if(opts.query){
    const qs = new URLSearchParams();
    for(const k in opts.query){
      const v = opts.query[k];
      if(v !== "" && v != null) qs.append(k, v);
    }
    const s = qs.toString();
    if(s) url += (url.includes("?") ? "&" : "?") + s;
  }
  const ctrl = new AbortController();
  const timer = setTimeout(() => ctrl.abort(), 20000);
  let res, data;
  try{
    res = await fetch(url, { method: opts.method || "GET", headers, body: opts.body ? JSON.stringify(opts.body) : undefined, signal: ctrl.signal });
    data = await res.json();
  }catch(e){
    clearTimeout(timer);
    toast(e && e.name === "AbortError" ? "请求超时，请重试" : ("网络错误：" + (e && e.message || e)), "err");
    return { ok:false, error:"network" };
  }
  clearTimeout(timer);
  if(res.status === 401 || (data && data.error === "unauthorized")){
    logout(true);
    return data || { ok:false, error:"unauthorized" };
  }
  return data || { ok:false, error:"server_error" };
}

/* ============================ 轻提示 ============================ */
function toast(msg, kind){
  const d = document.createElement("div");
  d.className = "toast" + (kind ? " " + kind : "");
  d.textContent = msg;
  $("toasts").appendChild(d);
  setTimeout(() => d.remove(), kind === "err" ? 6000 : 3000);
}
function copyText(text, okMsg){
  const t = String(text == null ? "" : text);
  const done = () => toast(okMsg || "已复制", "ok");
  if(navigator.clipboard && navigator.clipboard.writeText){
    navigator.clipboard.writeText(t).then(done).catch(() => fallbackCopy(t, done));
  }else fallbackCopy(t, done);
}
function fallbackCopy(t, done){
  try{
    const ta = document.createElement("textarea");
    ta.value = t; ta.style.position = "fixed"; ta.style.opacity = "0";
    document.body.appendChild(ta); ta.select(); document.execCommand("copy"); ta.remove(); done();
  }catch(e){ toast("复制失败，请手动选择", "err"); }
}

/* ============================ 弹窗 / 抽屉 ============================ */
function layer(){ return $("layer"); }
function setModalError(mask, msg){
  const box = mask.querySelector("[data-err]");
  if(!box) return;
  if(msg){ box.textContent = msg; box.classList.remove("hidden"); }
  else { box.textContent = ""; box.classList.add("hidden"); }
}
function modal(o){
  o = o || {};
  const mask = document.createElement("div");
  mask.className = "modal-mask";
  mask.innerHTML =
    '<div class="modal" role="dialog" aria-modal="true" style="width:min(' + (o.width || 560) + 'px,96vw)">' +
      '<div class="modal-hd"><div><h3>' + esc(o.title || "") + '</h3>' +
        (o.sub ? '<div class="sub">' + esc(o.sub) + '</div>' : '') + '</div>' +
        '<span class="spacer"></span><button class="icon-btn" data-close aria-label="关闭">' + ic("x") + '</button></div>' +
      '<div class="modal-bd"><div class="form-error hidden" data-err></div>' + (o.body || "") + '</div>' +
      '<div class="modal-ft">' + (o.noCancel ? "" : '<button data-close>' + esc(o.cancelText || "取消") + '</button>') +
        '<button class="btn primary" data-ok>' + esc(o.okText || "确定") + '</button></div>' +
    '</div>';
  layer().appendChild(mask);
  const close = () => { if(mask.parentNode) mask.remove(); document.removeEventListener("keydown", onKey); if(o.onClose) o.onClose(false); };
  const okBtn = mask.querySelector("[data-ok]");
  function onKey(e){ if(e.key === "Escape"){ e.stopPropagation(); close(); } }
  document.addEventListener("keydown", onKey);
  mask.addEventListener("click", e => { if(e.target === mask || e.target.closest("[data-close]")) close(); });
  okBtn.addEventListener("click", async () => {
    if(okBtn.disabled) return;
    setModalError(mask, "");
    okBtn.disabled = true;
    const old = okBtn.textContent;
    okBtn.textContent = "处理中…";
    try{
      const ret = o.onOk ? await o.onOk(mask) : true;
      if(ret !== false){ mask.remove(); document.removeEventListener("keydown", onKey); if(o.onClose) o.onClose(true); }
    }catch(e){
      setModalError(mask, (e && e.message) || String(e));
    }finally{
      okBtn.disabled = false;
      okBtn.textContent = old;
    }
  });
  setTimeout(() => {
    const f = mask.querySelector("input,select,textarea");
    if(f) f.focus();
  }, 30);
  return { el: mask, close };
}
function confirmBox(o){
  o = o || {};
  return new Promise(resolve => {
    let settled = false;
    const finish = v => { if(!settled){ settled = true; resolve(v); } };
    const m = modal({
      title: o.title || "确认操作",
      width: o.width || 440,
      okText: o.okText || "确定",
      cancelText: o.cancelText || "取消",
      body: '<div class="hint" style="font-size:13px;color:var(--fg-2);line-height:1.85">' + (o.text || "") + '</div>' +
        (o.requireText ? '<div class="field" style="margin-top:12px"><label>请输入 <b class="mono">' + esc(o.requireText) + '</b> 以确认</label><input data-cfm autocomplete="off" /></div>' : ''),
      onOk: async mask => {
        if(o.requireText){
          const v = (mask.querySelector("[data-cfm]") || {}).value || "";
          if(v.trim() !== o.requireText) throw new Error("输入不匹配，请重新输入");
        }
        finish(true);
        return true;
      },
      onClose: ok => { if(!ok) finish(false); },
    });
    if(o.danger){ const b = m.el.querySelector("[data-ok]"); b.classList.remove("primary"); b.classList.add("danger"); }
  });
}
let drawerEl = null;
function closeDrawer(){
  if(!drawerEl) return;
  drawerEl.mask.remove(); drawerEl.panel.remove();
  drawerEl = null;
  document.removeEventListener("keydown", drawerKey);
}
function drawerKey(e){ if(e.key === "Escape") closeDrawer(); }
function drawer(o){
  closeDrawer();
  const mask = document.createElement("div");
  mask.className = "overlay";
  const panel = document.createElement("div");
  panel.className = "drawer";
  panel.setAttribute("role", "dialog");
  panel.setAttribute("aria-modal", "true");
  panel.innerHTML =
    '<div class="drawer-hd"><div><h3>' + esc(o.title || "") + '</h3>' +
      (o.sub ? '<div class="sub">' + o.sub + '</div>' : '') + '</div>' +
      '<span class="spacer"></span><button class="icon-btn" data-close aria-label="关闭">' + ic("x") + '</button></div>' +
    '<div class="drawer-bd">' + (o.body || "") + '</div>' +
    (o.footer ? '<div class="drawer-ft">' + o.footer + '</div>' : '');
  layer().appendChild(mask);
  layer().appendChild(panel);
  mask.addEventListener("click", closeDrawer);
  panel.addEventListener("click", e => { if(e.target.closest("[data-close]")) closeDrawer(); });
  document.addEventListener("keydown", drawerKey);
  drawerEl = { mask, panel };
  return drawerEl;
}

/* ============================ 表格 ============================ */
function Table(host, opt){
  this.host = host;
  this.o = Object.assign({
    columns: [], pageSize: 20, selectable: false,
    emptyTitle: "暂无数据", emptyDesc: "", rowKey: r => r && r.user_no,
    onRow: null, onSelect: null,
  }, opt || {});
  this.all = []; this.view = []; this.page = 1; this.size = this.o.pageSize;
  this.sortKey = ""; this.dir = 1; this.sel = new Set();
  this.host.addEventListener("click", e => this._click(e));
  this.host.addEventListener("change", e => this._change(e));
}
Table.prototype.key = function(r){ try{ return String(this.o.rowKey(r)); }catch(e){ return ""; } };
Table.prototype.set = function(rows){
  this.all = rows || [];
  const keys = new Set(this.all.map(r => this.key(r)));
  [...this.sel].forEach(k => { if(!keys.has(k)) this.sel.delete(k); });
  this.page = 1;
  this.render();
};
Table.prototype.selected = function(){ return this.all.filter(r => this.sel.has(this.key(r))); };
Table.prototype.pages = function(){ return Math.max(1, Math.ceil(this.all.length / this.size)); };
Table.prototype._sorted = function(){
  const rows = this.all.slice();
  if(this.sortKey){
    const col = this.o.columns.find(c => c.key === this.sortKey);
    const val = col && col.sortVal ? col.sortVal : (r => r[this.sortKey]);
    rows.sort((a, b) => {
      const x = val(a), y = val(b);
      if(x == null && y == null) return 0;
      if(x == null) return 1;
      if(y == null) return -1;
      if(typeof x === "number" && typeof y === "number") return (x - y) * this.dir;
      return String(x).localeCompare(String(y), "zh-CN") * this.dir;
    });
  }
  return rows;
};
Table.prototype.render = function(){
  const all = this._sorted();
  const pages = Math.max(1, Math.ceil(all.length / this.size));
  if(this.page > pages) this.page = pages;
  const start = (this.page - 1) * this.size;
  this.view = all.slice(start, start + this.size);
  const cols = this.o.columns;
  if(!all.length){
    this.host.innerHTML = '<div class="empty"><div class="t">' + esc(this.o.emptyTitle) + '</div>' +
      (this.o.emptyDesc ? '<div class="d">' + esc(this.o.emptyDesc) + '</div>' : '') + '</div>';
    if(this.o.onSelect) this.o.onSelect([]);
    return;
  }
  const allSel = this.view.length && this.view.every(r => this.sel.has(this.key(r)));
  const head = (this.o.selectable ? '<th class="check"><input type="checkbox" data-check-all aria-label="全选"' + (allSel ? " checked" : "") + ' /></th>' : "") +
    cols.map(c => {
      const cls = (c.align === "right" ? "num " : c.align === "center" ? "center " : "") + (c.sortable ? "sortable" : "");
      const arrow = c.sortable ? '<span class="sarrow">' + (this.sortKey === c.key ? (this.dir > 0 ? "▲" : "▼") : "↕") + '</span>' : "";
      return '<th class="' + cls.trim() + '"' + (c.sortable ? ' data-sort="' + esc(c.key) + '"' : "") +
        (c.width ? ' style="width:' + esc(c.width) + '"' : "") + '>' + esc(c.label) + arrow + '</th>';
    }).join("");
  const body = this.view.map((r, i) => {
    const k = this.key(r);
    const tds = cols.map(c => {
      const cls = (c.align === "right" ? "num" : c.align === "center" ? "center" : "") + (c.cls ? " " + c.cls : "");
      const v = c.render ? c.render(r) : esc(r[c.key] == null || r[c.key] === "" ? "—" : r[c.key]);
      return '<td class="' + cls.trim() + '">' + v + '</td>';
    }).join("");
    return '<tr data-i="' + i + '" class="' + (this.sel.has(k) ? "sel" : "") + '">' +
      (this.o.selectable ? '<td class="check"><input type="checkbox" data-check="' + esc(k) + '"' + (this.sel.has(k) ? " checked" : "") + ' aria-label="选择" /></td>' : "") +
      tds + '</tr>';
  }).join("");
  const sizeSel = [20, 50, 100].map(n => '<option value="' + n + '"' + (n === this.size ? " selected" : "") + '>' + n + ' 条/页</option>').join("");
  const pager = '<div class="pager"><span>第 ' + (start + 1) + '–' + (start + this.view.length) + ' 条 / 共 ' + all.length + ' 条</span>' +
    '<select data-size aria-label="每页条数">' + sizeSel + '</select>' +
    '<span class="btn-group">' +
      '<button class="btn sm" data-page="prev"' + (this.page <= 1 ? " disabled" : "") + '>上一页</button>' +
      '<span style="padding:0 4px">' + this.page + ' / ' + pages + '</span>' +
      '<button class="btn sm" data-page="next"' + (this.page >= pages ? " disabled" : "") + '>下一页</button>' +
    '</span></div>';
  this.host.innerHTML = '<div class="table-wrap"><table class="tbl"><thead><tr>' + head + '</tr></thead><tbody>' + body + '</tbody></table></div>' + pager;
  if(this.o.onSelect) this.o.onSelect(this.selected());
};
Table.prototype._click = function(e){
  const th = e.target.closest("th[data-sort]");
  if(th){ const k = th.dataset.sort; if(this.sortKey === k) this.dir = -this.dir; else { this.sortKey = k; this.dir = 1; } this.render(); return; }
  const p = e.target.closest("[data-page]");
  if(p){
    const v = p.dataset.page;
    if(v === "prev") this.page = Math.max(1, this.page - 1);
    else if(v === "next") this.page = Math.min(this.pages(), this.page + 1);
    if(this.o.onPage) this.o.onPage(this.page);
    this.render();
    return;
  }
  if(e.target.closest("input,button,select,a")) return;
  const tr = e.target.closest("tr[data-i]");
  if(tr && this.o.onRow){
    const row = this.view[+tr.dataset.i];
    if(row) this.o.onRow(row);
  }
};
Table.prototype._change = function(e){
  const t = e.target;
  if(t.matches("[data-size]")){ this.size = num(t.value) || 20; this.page = 1; this.render(); return; }
  if(t.matches("[data-check-all]")){
    const on = t.checked;
    this.view.forEach(r => { const k = this.key(r); on ? this.sel.add(k) : this.sel.delete(k); });
    this.render();
    return;
  }
  if(t.matches("[data-check]")){
    const k = t.dataset.check;
    t.checked ? this.sel.add(k) : this.sel.delete(k);
    this.render();
  }
};
function mountTable(key, hostId, opt){
  const host = $(hostId);
  if(!host) return null;
  const t = new Table(host, opt);
  S.tables[key] = t;
  return t;
}

/* ============================ 页面骨架 ============================ */
function pageHd(title, sub, actions){
  return '<div class="page-hd"><div><h1 class="page-title">' + esc(title) + '</h1>' +
    (sub ? '<div class="page-sub">' + sub + '</div>' : '') + '</div>' +
    (actions ? '<div class="page-actions">' + actions + '</div>' : '') + '</div>';
}
function panel(title, body, actions, opt){
  opt = opt || {};
  return '<div class="card' + (opt.cls ? " " + opt.cls : "") + '">' +
    (title ? '<div class="card-hd"><div class="card-title">' + title + '</div>' +
      (opt.sub ? '<div class="card-sub">' + opt.sub + '</div>' : "") +
      (actions ? '<div class="card-actions">' + actions + '</div>' : "") + '</div>' : "") +
    '<div class="card-bd' + (opt.flush ? " flush" : opt.tight ? " tight" : "") + '">' + body + '</div></div>';
}
function emptyBox(title, desc, action){
  return '<div class="empty"><div class="t">' + esc(title) + '</div>' +
    (desc ? '<div class="d">' + desc + '</div>' : "") +
    (action ? '<div style="margin-top:14px">' + action + '</div>' : "") + '</div>';
}
function errorBox(msg){
  return '<div class="card"><div class="empty"><div class="t">加载失败</div><div class="d">' + esc(msg) + '</div>' +
    '<div style="margin-top:14px"><button class="btn" data-act="refresh">重试</button></div></div></div>';
}
function orgName(code){
  const o = S.orgs.find(x => x.org_code === code);
  return o ? o.org_name : (code || "—");
}
function orgOptions(sel, allLabel){
  return (allLabel != null ? '<option value="">' + esc(allLabel) + '</option>' : "") +
    S.orgs.map(o => '<option value="' + esc(o.org_code) + '"' + (sel === o.org_code ? " selected" : "") + '>' +
      esc(o.org_name) + '（' + esc(o.org_code) + '）</option>').join("");
}
function orgRequired(msg){
  return '<div class="card"><div class="empty"><div class="t">先选择要管理的学校</div><div class="d">' + esc(msg || "教学权限、功能授权按学校配置。") + '</div>' +
    '<div class="btn-group" style="justify-content:center;margin-top:14px">' +
    (S.orgs.length ? S.orgs.map(o => '<button class="btn" data-act="org.choose" data-org="' + esc(o.org_code) + '">' + esc(o.org_name) + '</button>').join("")
      : '<span class="muted">还没有学校</span>') + '</div></div></div>';
}

/* ============================ 认证 ============================ */
const isSuper = () => !!(S.me && S.me.role === "superadmin");

function showLogin(){
  $("shell").classList.add("hidden");
  $("login").classList.remove("hidden");
  setTimeout(() => { const el = $("lg-acc"); if(el) el.focus(); }, 40);
}
function logout(silent){
  if(!silent && S.token) api("/auth/logout", { method:"POST" }).catch(() => {});
  S.token = ""; S.me = null; S.users = []; S.ulist.clear();
  localStorage.removeItem(LS_TOKEN);
  closeDrawer();
  showLogin();
  if(!silent) toast("已退出登录", "ok");
}
async function doLogin(){
  const acc = ($("lg-acc").value || "").trim();
  const pwd = $("lg-pwd").value || "";
  const err = $("login-err");
  err.classList.add("hidden");
  if(!acc){ err.textContent = "请填写账号"; err.classList.remove("hidden"); return; }
  if(!pwd){ err.textContent = "请填写密码"; err.classList.remove("hidden"); return; }
  const btn = $("lg-btn");
  btn.disabled = true; btn.textContent = "登录中…";
  const r = await api("/auth/login", { method:"POST", body:{ account: acc, password: pwd } });
  btn.disabled = false; btn.textContent = "登录";
  if(!r || !r.ok){
    err.textContent = "登录失败：" + errText(r && r.error);
    err.classList.remove("hidden");
    return;
  }
  S.token = r.token;
  localStorage.setItem(LS_TOKEN, S.token);
  $("lg-pwd").value = "";
  await boot();
}

/* ============================ 导航与路由 ============================ */
const NAV = [
  { group:"", items:[ { id:"overview", label:"概览", icon:"home" } ] },
  { group:"学校与授权", items:[
    { id:"schools", label:"学校", icon:"school" },
    { id:"codes", label:"授权码", icon:"key" },
  ]},
  { group:"账号", items:[
    { id:"accounts/teachers", label:"教师", icon:"users" },
    { id:"accounts/parents", label:"家长", icon:"users" },
    { id:"permissions/roles", label:"教学权限", icon:"shield" },
  ]},
  { group:"安全与日志", items:[
    { id:"security/logins", label:"登录记录", icon:"shield" },
    { id:"security/audit", label:"操作审计", icon:"shield" },
  ]},
  { group:"系统", items:[
    { id:"system/admins", label:"管理员", icon:"gear", superOnly:true },
    { id:"system/features", label:"功能授权", icon:"gear" },
    { id:"system/settings", label:"阅卷中转", icon:"gear", superOnly:true },
  ]},
];
function buildNav(){
  const nav = $("nav");
  nav.innerHTML = NAV.map(g => {
    const items = g.items.filter(it => !it.superOnly || isSuper());
    if(!items.length) return "";
    return (g.group ? '<div class="nav-group">' + esc(g.group) + '</div>' : "") +
      items.map(it => '<button class="nav-item" data-nav="' + it.id + '">' + ic(it.icon) + '<span>' + esc(it.label) + '</span></button>').join("");
  }).join("");
}
function routeId(){
  const raw = (location.hash || "").replace(/^#\/?/, "").trim();
  return raw || "overview";
}
function go(id){
  if(routeId() === id) renderRoute();
  else location.hash = "#/" + id;
}
function markNav(){
  const id = routeId();
  document.querySelectorAll("[data-nav]").forEach(b => {
    const target = b.dataset.nav;
    b.classList.toggle("active", id === target || id.startsWith(target + "/") || (target === "overview" && id === ""));
  });
}
const PAGES = {
  "overview": pageOverview,
  "schools": pageSchools,
  "codes": pageCodes,
  "accounts/teachers": seq => pageAccounts("user", seq),
  "accounts/parents": seq => pageAccounts("parent", seq),
  "permissions/roles": seq => pagePermissions("roles", seq),
  "permissions/classes": seq => pagePermissions("classes", seq),
  "permissions/rosters": seq => pagePermissions("rosters", seq),
  "security/logins": pageLogins,
  "security/audit": pageAudit,
  "system/admins": pageAdmins,
  "system/features": pageFeatures,
  "system/settings": pageSettings,
};
async function renderRoute(){
  const id = routeId();
  const fn = PAGES[id] || PAGES["overview"];
  markNav();
  const main = $("main");
  main.innerHTML = '<div class="card"><div class="skeleton"><i></i><i></i><i></i><i></i></div></div>';
  const seq = ++S.seq;
  try{
    await fn(seq);
  }catch(e){
    console.error(e);
    if(seq === S.seq) main.innerHTML = errorBox((e && e.message) || "页面渲染异常");
  }
}

/* ============================ 页面：概览 ============================ */
function licTag(u){
  if(u.role === "admin" || u.role === "superadmin")
    return '<span class="tag mut">' + (u.role === "superadmin" ? "超级管理员" : "管理员") + '</span>';
  if(u.license_status === "ACTIVE"){
    const d = typeof u.days_left === "number" ? u.days_left : null;
    if(d !== null && d <= 7) return '<span class="tag warn">' + (d <= 0 ? "今天到期" : d + " 天到期") + '</span>';
    return '<span class="tag ok">未到期</span>';
  }
  return '<span class="tag danger">已过期</span>';
}
function daysText(u){
  if(u.role !== "user") return "—";
  if(u.license_status !== "ACTIVE") return '<span style="color:var(--danger)">已过期 ' + Math.abs(num(u.days_left)) + ' 天</span>';
  return fmtDay(u.license_expire_at) + ' <span class="muted">· 剩 ' + num(u.days_left) + ' 天</span>';
}
function childrenText(r){
  const kids = r.children || [];
  if(!kids.length) return '<span class="muted">未绑定孩子</span>';
  return '<div class="chips">' + kids.slice(0, 3).map(k =>
    '<span class="chip-item">' + esc(k.class_name || "") + (k.class_name ? " " : "") + esc(k.name || k.no || "") + '</span>').join("") +
    (kids.length > 3 ? '<span class="chip-item">+' + (kids.length - 3) + '</span>' : "") + '</div>';
}
function teachText(list){
  if(!list || !list.length) return '<span class="muted">未设置</span>';
  return '<div class="chips">' + list.map(t => '<span class="chip-item">' + esc(t.grade || "") + esc(t.subject || "") + '</span>').join("") + '</div>';
}
function userName(u){ return u.real_name || u.phone || ("用户 " + u.user_no); }

let lastOverview = null;
async function pageOverview(seq){
  const [st, ur, cr, au, lr] = await Promise.all([
    api("/stats"),
    api("/user/list", { query:{ limit: 1000 } }),
    api("/code/list", { query:{ limit: 1000 } }),
    api("/audit/list", { query:{ limit: 8 } }),
    api("/login/list", { query:{ limit: 1000 } }),
  ]);
  if(seq !== S.seq) return;
  if(!st || !st.ok) { $("main").innerHTML = errorBox(errText(st && st.error)); return; }
  const users = (ur && ur.items) || [];
  S.users = users;
  S.ulist = new Map(users.map(u => [u.user_no, u]));
  const teachers = users.filter(u => u.role === "user");
  const parents = users.filter(u => u.role === "parent");
  const expiring = teachers.filter(u => typeof u.days_left === "number" && u.days_left >= 0 && u.days_left <= 30)
    .sort((a, b) => a.days_left - b.days_left);
  const exp7 = expiring.filter(u => u.days_left <= 7);
  const expired = teachers.filter(u => u.license_status !== "ACTIVE");
  const codes = (cr && cr.items) || [];
  S.codes = codes;
  const unused = codes.filter(c => c.status === "UNUSED");
  const used = codes.filter(c => c.status === "USED");
  const actRate = (used.length + unused.length) ? Math.round(used.length * 100 / (used.length + unused.length)) : null;
  const logs = (lr && lr.items) || [];
  const now = Date.now();
  const teacherNos = new Set(teachers.map(u => u.user_no));
  const active7 = new Set(logs.filter(x => now - parseAt(x.at) < 7 * 86400e3 && teacherNos.has(x.user_no)).map(x => x.user_no)).size;
  const audit = (au && (au.items || au.rows || au.logs)) || [];
  lastOverview = { teachers, parents, expiring, expired, unused, actRate, active7, logs };

  const batches = {};
  unused.forEach(c => { const b = c.batch_no || "未命名批次"; batches[b] = (batches[b] || 0) + 1; });

  const alerts = [];
  if(exp7.length){
    alerts.push({ kind:"warn", icon:"warn", title: exp7.length + " 个账号将在 7 天内到期",
      desc: exp7.slice(0, 3).map(u => userName(u) + "（剩 " + u.days_left + " 天）").join("、") + (exp7.length > 3 ? " 等" : ""),
      acts: '<button class="btn sm" data-act="expiring.show">查看名单</button><button class="btn sm primary" data-act="go" data-to="accounts/teachers">去处理</button>' });
  }
  if(expired.length){
    alerts.push({ kind:"danger", icon:"warn", title: expired.length + " 个账号授权已过期",
      desc: "过期后账号仍保留，但教学平台与阅卷功能不可用。",
      acts: '<button class="btn sm" data-act="expired.show">查看名单</button>' });
  }
  Object.keys(batches).forEach(b => {
    alerts.push({ kind:"info", icon:"info", title: '批次「' + b + '」有 ' + batches[b] + ' 张授权码尚未激活',
      desc: "发出去没人兑的码，通常意味着老师没收到或不知道流程。",
      acts: '<button class="btn sm" data-act="go" data-to="codes">查看授权码</button>' });
  });
  if(!alerts.length){
    alerts.push({ kind:"ok", icon:"check", title:"今天没有需要处理的事项", desc:"到期、授权码、异常登录都在正常范围内。", acts:"" });
  }

  const expireRows = expiring.slice(0, 5).map(u =>
    '<div class="row" style="padding:8px 0;border-bottom:1px solid var(--line-2)">' +
      '<div class="grow"><div class="cell-main">' + esc(userName(u)) + '</div>' +
      '<div class="cell-sub">' + esc(u.org_name || u.org_code || "—") + ' · ' + esc(u.phone) + '</div></div>' +
      '<span class="tag ' + (u.days_left <= 7 ? "warn" : "mut") + '">' + u.days_left + ' 天</span>' +
      '<button class="btn xs" data-act="user.license" data-no="' + u.user_no + '">改到期</button>' +
    '</div>').join("");

  const weeks = weeklyBuckets(logs, 12);
  const activeLine = '近 7 天有 ' + active7 + ' 位老师登录';

  const statCards =
    '<div class="stat clickable" data-act="alerts.goto"><div class="stat-label">待处理</div>' +
      '<div class="stat-value' + (alerts[0].kind === "ok" ? "" : ' stat-warn') + '">' + (alerts[0].kind === "ok" ? 0 : alerts.length) + '<small>项</small></div>' +
      '<div class="stat-foot">' + (alerts[0].kind === "ok" ? "一切正常" : "到期 / 未激活 / 异常") + '</div></div>' +
    '<div class="stat clickable" data-act="go" data-to="accounts/teachers"><div class="stat-label">教师账号</div>' +
      '<div class="stat-value">' + teachers.length + '<small>人</small></div>' +
      '<div class="stat-foot">' + activeLine + '</div></div>' +
    '<div class="stat clickable" data-act="go" data-to="accounts/parents"><div class="stat-label">家长账号</div>' +
      '<div class="stat-value">' + parents.length + '<small>人</small></div>' +
      '<div class="stat-foot">查看成绩的家长侧入口</div></div>' +
    '<div class="stat clickable" data-act="go" data-to="codes"><div class="stat-label">未使用授权码</div>' +
      '<div class="stat-value">' + unused.length + '<small>张</small></div>' +
      '<div class="stat-foot">' + (actRate === null ? "还没有发过码" : "激活率 " + actRate + "%") + '</div></div>' +
    '<div class="stat clickable" data-act="expiring.show"><div class="stat-label">30 天内到期</div>' +
      '<div class="stat-value">' + expiring.length + '<small>人</small></div>' +
      '<div class="stat-foot">' + (expired.length ? "已过期 " + expired.length + " 人" : "暂无过期账号") + '</div></div>';

  const alertHtml = alerts.map(a =>
    '<div class="alert ' + (a.kind === "ok" ? "" : a.kind) + '">' +
      '<div class="alert-ic">' + ic(a.icon) + '</div>' +
      '<div class="alert-body"><div class="alert-title">' + esc(a.title) + '</div>' +
      (a.desc ? '<div class="alert-desc">' + esc(a.desc) + '</div>' : "") + '</div>' +
      (a.acts ? '<div class="alert-act">' + a.acts + '</div>' : "") + '</div>').join("");

  const activity = audit.length ? audit.map(it =>
    '<div class="row" style="padding:9px 0;border-bottom:1px solid var(--line-2);align-items:flex-start">' +
      '<div class="grow"><div style="font-size:13px">' + esc(auditText(it.action)) + '</div>' +
      '<div class="cell-sub">' + esc(it.actor_label || auditActor(it.actor)) + ' · ' + esc(it.ip || "—") + '</div></div>' +
      '<span class="muted" style="font-size:12px;white-space:nowrap">' + rel(it.at || it.created_at) + '</span></div>').join("")
    : '<div class="empty" style="padding:26px"><div class="d">还没有操作记录</div></div>';

  $("main").innerHTML =
    pageHd(
      greeting() + (isSuper() ? "" : "，" + (S.me.real_name || S.me.phone || "")),
      (S.org ? orgName(S.org) : "全部学校") + " · " + fmtDay(new Date().toISOString()) + " · 数据实时",
      '<button class="btn" data-act="refresh">刷新</button>'
    ) +
    '<div class="grid-stats">' + statCards + '</div>' +
    panel("待办", '<div class="alerts">' + alertHtml + '</div>', "", { tight:true }) +
    '<div class="ov-grid">' +
      panel("使用趋势", '<div class="legend"><span><i style="background:var(--pri)"></i>登录与打开次数（近 12 周）</span></div>' + sparkline(weeks),
        "", {}) +
      panel("到期风险", expireRows || '<div class="empty" style="padding:26px"><div class="d">30 天内没有到期账号</div></div>',
        '<button class="btn sm ghost" data-act="expiring.show">全部</button>', { tight:true }) +
    '</div>' +
    panel("最近动态", activity, '<button class="btn sm ghost" data-act="go" data-to="security/audit">全部审计</button>', { tight:true });
}
function greeting(){
  const h = new Date().getHours();
  if(h < 6) return "夜深了";
  if(h < 12) return "早上好";
  if(h < 14) return "中午好";
  if(h < 18) return "下午好";
  return "晚上好";
}
function weeklyBuckets(items, n){
  const week = 7 * 86400e3, now = Date.now();
  const out = [];
  for(let i = n - 1; i >= 0; i--){
    const end = now - i * week;
    out.push({ start: end - week, end, count: 0 });
  }
  (items || []).forEach(it => {
    const t = parseAt(it.at);
    if(isNaN(t)) return;
    for(const b of out){ if(t >= b.start && t < b.end){ b.count++; break; } }
  });
  return out;
}
function sparkline(buckets){
  const w = 560, h = 148, padL = 10, padB = 20, top = 14;
  const max = Math.max(1, ...buckets.map(b => b.count));
  const bw = (w - padL * 2) / buckets.length;
  const plot = h - padB - top;
  const grid = [0.25, 0.5, 0.75].map(k => {
    const y = h - padB - plot * k;
    return '<line class="axis" x1="' + padL + '" y1="' + y.toFixed(1) + '" x2="' + (w - padL) + '" y2="' + y.toFixed(1) + '" stroke-dasharray="3 4" opacity=".7"/>';
  }).join("");
  const bars = buckets.map((b, i) => {
    const bh = Math.max(2, plot * b.count / max);
    const x = padL + i * bw + bw * .2;
    const y = h - padB - bh;
    return '<rect class="bar" x="' + x.toFixed(1) + '" y="' + y.toFixed(1) + '" width="' + (bw * .6).toFixed(1) +
      '" height="' + bh.toFixed(1) + '" rx="2"><title>' + monthDay(b.start) + ' 起：' + b.count + ' 次</title></rect>';
  }).join("");
  const labels = buckets.map((b, i) => (i % 3 === 0)
    ? '<text x="' + (padL + i * bw + bw / 2).toFixed(1) + '" y="' + (h - 5) + '" text-anchor="middle">' + monthDay(b.start) + '</text>' : "").join("");
  const peak = '<text x="' + (w - padL) + '" y="' + (top - 2) + '" text-anchor="end">峰值 ' + max + ' 次/周</text>';
  return '<svg class="spark" viewBox="0 0 ' + w + ' ' + h + '" preserveAspectRatio="xMidYMid meet">' +
    '<line class="axis" x1="' + padL + '" y1="' + (h - padB) + '" x2="' + (w - padL) + '" y2="' + (h - padB) + '"/>' +
    grid + bars + labels + peak + '</svg>';
}

/* ============================ 页面：学校 ============================ */
async function pageSchools(seq){
  await ensureOrgs();
  const [st, ur] = await Promise.all([
    api("/stats"),
    api("/user/list", { query:{ limit: 1000 } }),
  ]);
  if(seq !== S.seq) return;
  const users = (ur && ur.items) || [];
  S.users = users; S.ulist = new Map(users.map(u => [u.user_no, u]));
  const byOrg = {};
  ((st && st.by_org) || []).forEach(o => { byOrg[o.org_code] = o; });
  const orgs = S.orgs.map(o => {
    const us = users.filter(u => u.org_code === o.org_code);
    const teachers = us.filter(u => u.role === "user");
    const parents = us.filter(u => u.role === "parent");
    const exps = teachers.map(u => u.license_expire_at).filter(Boolean).sort();
    return {
      ...o,
      teachers: teachers.length,
      parents: parents.length,
      unused_codes: (byOrg[o.org_code] || {}).unused_codes || 0,
      expired: teachers.filter(u => u.license_status !== "ACTIVE").length,
      earliest: exps[0] || "",
      user_count: us.length,
    };
  });
  $("main").innerHTML =
    pageHd("学校", "每所学校一份授权：教师账号、授权码、功能开关都挂在学校的编码下。",
      (isSuper() ? '<button class="btn primary" data-act="org.create">新建学校</button>' : "")) +
    panel("学校列表", '<div id="org-table"></div>', "", { flush:true });
  S.schools = orgs;
  const t = mountTable("orgs", "org-table", {
    rowKey: r => r.org_code,
    onRow: r => showSchool(r),
    columns: [
      { key:"org_name", label:"学校", sortable:true, render: r => '<div class="cell-main">' + esc(r.org_name) + '</div><div class="cell-sub mono">' + esc(r.org_code) + '</div>' },
      { key:"status", label:"状态", render: r => r.status === "active" ? '<span class="tag ok">启用</span>' : '<span class="tag danger">停用</span>' },
      { key:"teachers", label:"教师", align:"right", sortable:true },
      { key:"parents", label:"家长", align:"right", sortable:true },
      { key:"unused_codes", label:"未用码", align:"right", sortable:true },
      { key:"expired", label:"已过期", align:"right", sortable:true, render: r => r.expired ? '<span class="tag danger">' + r.expired + '</span>' : '<span class="muted">0</span>' },
      { key:"earliest", label:"最早到期", sortable:true, render: r => r.earliest ? fmtDay(r.earliest) : '<span class="muted">—</span>' },
      { key:"ops", label:"", align:"right", render: r => '<div class="ops">' +
          '<button class="btn sm" data-act="org.edit" data-org="' + esc(r.org_code) + '">编辑</button>' +
          '<button class="btn sm ghost" data-act="school.open" data-org="' + esc(r.org_code) + '">详情</button></div>' },
    ],
    emptyTitle:"还没有学校",
    emptyDesc:"先新建一所学校，再生成授权码发给老师。",
  });
  t.set(orgs);
}
function showSchool(o){
  const body =
    '<dl class="kv">' +
      '<dt>学校编码</dt><dd class="mono">' + esc(o.org_code) + '</dd>' +
      '<dt>状态</dt><dd>' + (o.status === "active" ? '<span class="tag ok">启用</span>' : '<span class="tag danger">停用</span>') + '</dd>' +
      '<dt>教师</dt><dd>' + o.teachers + ' 人（已过期 ' + o.expired + '）</dd>' +
      '<dt>家长</dt><dd>' + o.parents + ' 人</dd>' +
      '<dt>未用授权码</dt><dd>' + o.unused_codes + ' 张</dd>' +
      '<dt>最早到期</dt><dd>' + (o.earliest ? fmtDay(o.earliest) : "—") + '</dd>' +
    '</dl>' +
    '<div class="section-t">快捷入口</div>' +
    '<div class="btn-group">' +
      '<button class="btn" data-act="school.jump" data-org="' + esc(o.org_code) + '" data-to="accounts/teachers">教师账号</button>' +
      '<button class="btn" data-act="school.jump" data-org="' + esc(o.org_code) + '" data-to="codes">授权码</button>' +
      '<button class="btn" data-act="school.jump" data-org="' + esc(o.org_code) + '" data-to="permissions/roles">教学权限</button>' +
      '<button class="btn" data-act="school.jump" data-org="' + esc(o.org_code) + '" data-to="system/features">功能授权</button>' +
    '</div>' +
    '<p class="hint" style="margin-top:14px">席位与合同信息将在后续版本登记；当前按实际授权账号数展示。</p>';
  drawer({
    title: o.org_name,
    sub: '<span class="mono">' + esc(o.org_code) + '</span> · ' + o.teachers + ' 名教师',
    body,
    footer: isSuper() ? '<button class="btn" data-act="org.edit" data-org="' + esc(o.org_code) + '">编辑学校</button>' : "",
  });
}

/* ============================ 页面：授权码 ============================ */
async function pageCodes(seq){
  await ensureOrgs();
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  $("main").innerHTML =
    pageHd("授权码", "注册码用于新老师激活，续期码用于到期后延长；一码一户、用完即焚。每个码都能生成二维码与打印码卡。",
      '<button class="btn" data-act="codes.print">打印码卡</button>' +
      '<button class="btn" data-act="codes.export">导出 CSV</button>' +
      '<button class="btn primary" data-act="codes.gen">生成授权码</button>') +
    panel("筛选", '<div class="toolbar">' +
      (isSuper() ? '<div class="field wide"><label>学校</label><select id="cd-org" data-cd-filter>' + orgOptions(org, "全部学校") + '</select></div>' : "") +
      '<div class="field"><label>批次</label><input id="cd-batch" data-cd-filter placeholder="如 2026秋" style="width:130px" /></div>' +
      '<div class="field"><label>状态</label><select id="cd-status" data-cd-filter>' +
        '<option value="">全部</option><option value="UNUSED">未使用</option><option value="USED">已使用</option><option value="DISABLED">已作废</option></select></div>' +
      '<div class="field"><label>码包含</label><input id="cd-code" data-cd-filter placeholder="输入片段" style="width:130px" /></div>' +
      '<button class="btn" data-act="codes.search">查询</button>' +
      '<button class="btn ghost" data-act="codes.reset">重置</button>' +
      '</div>', "", {}) +
    panel("授权码列表", '<div id="cd-summary" class="hint" style="padding:2px 0 10px"></div><div id="cd-table"></div>',
      '<span class="hint">点击码可复制</span>', { flush:true });
  const t = mountTable("codes", "cd-table", {
    rowKey: r => r.code,
    columns: [
      { key:"code", label:"授权码", sortable:true, render: r => '<span class="mono link" data-act="codes.copy" data-code="' + esc(r.code) + '">' + esc(r.code) + '</span>' },
      { key:"org_code", label:"学校", sortable:true, render: r => esc(orgName(r.org_code)) },
      { key:"code_type", label:"类型", render: r => r.code_type === "REGISTER" ? "注册" : "续期" },
      { key:"duration_days", label:"天数", align:"right", sortable:true },
      { key:"status", label:"状态", render: r => codeTag(r.status) },
      { key:"batch_no", label:"批次", render: r => r.batch_no ? esc(r.batch_no) : '<span class="muted">—</span>' },
      { key:"used_by_user_no", label:"使用者", render: r => r.used_by_user_no ? '<span class="mono">' + r.used_by_user_no + '</span>' : '<span class="muted">—</span>' },
      { key:"used_at", label:"使用时间", sortable:true, render: r => '<span class="muted">' + (r.used_at ? fmt(r.used_at) : "—") + '</span>' },
      { key:"ops", label:"", align:"right", render: r => '<div class="ops">' +
          '<button class="btn sm ghost" data-act="codes.qr" data-code="' + esc(r.code) + '">二维码</button>' +
          (r.status === "UNUSED"
            ? '<button class="btn sm danger" data-act="codes.disable" data-code="' + esc(r.code) + '">作废</button>' : '') + '</div>' },
    ],
    emptyTitle:"还没有授权码",
    emptyDesc:"点右上角「生成授权码」，选好学校与数量，就能得到一批可发给老师的码。",
  });
  await loadCodes(t);
}
function codeTag(s){
  if(s === "UNUSED") return '<span class="tag info">未使用</span>';
  if(s === "USED") return '<span class="tag mut">已使用</span>';
  return '<span class="tag line">已作废</span>';
}
function codeFilters(){
  return {
    org_code: ($("cd-org") && $("cd-org").value) || "",
    batch_no: ($("cd-batch") && $("cd-batch").value.trim()) || "",
    status: ($("cd-status") && $("cd-status").value) || "",
    code: ($("cd-code") && $("cd-code").value.trim()) || "",
  };
}
async function loadCodes(t){
  t = t || S.tables["codes"];
  if(!t) return;
  const q = Object.assign({ limit: 1000 }, codeFilters());
  const r = await api("/code/list", { query: q });
  if(!r || !r.ok){ t.set([]); return; }
  const items = r.items || [];
  S.codes = items;
  const un = items.filter(x => x.status === "UNUSED").length;
  const us = items.filter(x => x.status === "USED").length;
  const dis = items.filter(x => x.status === "DISABLED").length;
  const sum = $("cd-summary");
  if(sum) sum.innerHTML = '共 <b>' + items.length + '</b> 张 · 未使用 <b style="color:var(--info)">' + un + '</b> · 已使用 <b>' + us + '</b> · 已作废 <b>' + dis + '</b>' +
    (r.total > items.length ? ' · 仅显示前 ' + items.length + ' 条，请缩小筛选范围' : "");
  t.set(items);
}

/* ============================ 页面：账号 ============================ */
const GRADES = ["一年级","二年级","三年级","四年级","五年级","六年级","七年级","八年级","九年级","高一","高二","高三"];
const SUBJECTS = ["语文","数学","英语","物理","化学","生物","道德与法治","历史","地理","科学","信息技术","体育","音乐","美术","劳动","心理"];

async function pageAccounts(role, seq){
  await ensureOrgs();
  const isTeacher = role === "user";
  const title = isTeacher ? "教师" : "家长";
  // 家长的学校归属来自「绑定的孩子」，同一家长可能有多个学校的孩子
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  $("main").innerHTML =
    pageHd(title + "账号", isTeacher
        ? "教师账号决定谁能登录客户端、谁能看到哪些成绩；任教与权限分开维护。"
        : "家长用手机号登录家长页查看孩子成绩；绑定关系由老师发码建立。",
      '<button class="btn" data-act="users.batchReset">批量重置密码</button>' +
      '<button class="btn" data-act="refresh">刷新</button>') +
    '<div class="card"><div class="card-hd">' +
      '<div class="seg"><button class="' + (isTeacher ? "active" : "") + '" data-act="go" data-to="accounts/teachers">教师</button>' +
      '<button class="' + (!isTeacher ? "active" : "") + '" data-act="go" data-to="accounts/parents">家长</button></div>' +
      '<div class="card-actions"><span class="hint" id="u-count"></span></div>' +
      '</div><div class="card-bd">' +
      '<div class="toolbar">' +
        '<div class="field wide"><label>搜索</label><input id="u-q" placeholder="手机号 / 姓名 / 学生姓名 / 班级" style="width:180px" /></div>' +
        (isSuper() ? '<div class="field"><label>学校</label><select id="u-org">' + orgOptions(org, "全部学校") + '</select></div>' : "") +
        (isTeacher ? '<div class="field"><label>年级</label><select id="u-grade"><option value="">全部</option>' +
          GRADES.map(g => '<option>' + g + '</option>').join("") + '</select></div>' +
          '<div class="field"><label>科目</label><select id="u-subject"><option value="">全部</option>' +
          SUBJECTS.map(x => '<option>' + x + '</option>').join("") + '</select></div>' : "") +
        '<div class="field"><label>账号状态</label><select id="u-status"><option value="">全部</option>' +
          '<option value="active">正常</option><option value="disabled">已停用</option></select></div>' +
        (isTeacher ? '<div class="field"><label>授权</label><select id="u-lic"><option value="">全部</option>' +
          '<option value="expiring">30 天内到期</option><option value="expired">已过期</option><option value="active">未到期</option></select></div>' : "") +
        '<button class="btn" data-act="users.search">查询</button>' +
        '<button class="btn ghost" data-act="users.reset">重置</button>' +
      '</div></div></div>' +
    '<div id="u-sel"></div>' +
    panel("", '<div id="u-table"></div>', "", { flush:true });
  const t = mountTable("accounts", "u-table", {
    selectable: true,
    pageSize: 20,
    rowKey: r => r.user_no,
    onRow: r => showUser(r),
    onSelect: rows => renderSelBar(rows, isTeacher),
    columns: [
      { key:"real_name", label:"姓名 / 手机", sortable:true, sortVal: r => r.real_name || r.phone, render: r =>
          '<div class="cell-main">' + esc(r.real_name || '<span class="muted">未填写</span>') + '</div>' +
          '<div class="cell-sub mono">' + esc(r.phone) + '</div>' },
      { key:"org_name", label:"学校", sortable:true, render: r => esc(r.org_name || r.org_code || "—") },
      isTeacher
        ? { key:"teaching", label:"任教", render: r => teachText(r.teaching) }
        : { key:"children", label:"孩子", render: r => childrenText(r) },
      ...(isTeacher ? [{ key:"license_status", label:"授权", sortable:true, sortVal: r => num(r.days_left), render: r => licTag(r) }] : []),
      ...(isTeacher ? [{ key:"license_expire_at", label:"到期", sortable:true, render: r => '<span class="nowrap">' + daysText(r) + '</span>' }] : []),
      { key:"status", label:"账号", render: r => r.status === "active" ? '<span class="tag ok">正常</span>' : '<span class="tag danger">停用</span>' },
      { key:"last_login", label:"最近登录", sortable:true, sortVal: r => parseAt(r.last_login && r.last_login.at) || 0, render: r => {
          const lg = r.last_login || {};
          if(!lg.at) return '<span class="muted">从未登录</span>';
          return '<div>' + fmt(lg.at) + '</div><div class="cell-sub">' + esc(lg.ip || "") + (lg.location ? " · " + esc(lg.location) : "") + '</div>';
        } },
      { key:"ops", label:"", align:"right", render: r => '<div class="ops">' +
          '<button class="btn sm ghost" data-act="user.detail" data-no="' + r.user_no + '">详情</button>' +
          '<button class="btn sm ghost" data-act="usr.more" data-no="' + r.user_no + '" aria-label="更多">' + ic("more") + '</button></div>' },
    ],
    emptyTitle:"没有匹配的账号",
    emptyDesc:"换个筛选条件试试，或先确认学校是否选对。",
  });
  await loadAccounts(t, role);
}
function renderSelBar(rows, isTeacher){
  const box = $("u-sel");
  if(!box) return;
  if(!rows.length){ box.innerHTML = ""; return; }
  box.innerHTML = '<div class="selbar">已选 <b>' + rows.length + '</b> 个账号' +
    '<span class="spacer"></span>' +
    '<button class="btn sm" data-act="users.disableSel">停用所选</button>' +
    (isTeacher ? '<button class="btn sm" data-act="users.enableSel">恢复启用</button>' : "") +
    '<button class="btn sm ghost" data-act="users.clearSel">取消选择</button></div>';
}
function userFilters(){
  return {
    q: ($("u-q") && $("u-q").value.trim()) || "",
    org_code: ($("u-org") && $("u-org").value) || "",
    grade: ($("u-grade") && $("u-grade").value) || "",
    subject: ($("u-subject") && $("u-subject").value) || "",
    status: ($("u-status") && $("u-status").value) || "",
  };
}
async function loadAccounts(t, role){
  t = t || S.tables["accounts"];
  // 查询 / 重置 / 批量操作后重新加载时不会带 role，按当前路由判断是教师还是家长
  role = role || (routeId().includes("parents") ? "parent" : "user");
  const f = userFilters();
  if(role === "parent") return loadParents(t, f);
  const r = await api("/user/list", { query: Object.assign({ limit: 1000 }, f) });
  if(!r || !r.ok){ t.set([]); return null; }
  let items = (r.items || []).filter(u => u.role === role);
  if(role === "user"){
    const lic = ($("u-lic") && $("u-lic").value) || "";
    if(lic === "expiring") items = items.filter(u => u.license_status === "ACTIVE" && num(u.days_left) <= 30);
    if(lic === "expired") items = items.filter(u => u.license_status !== "ACTIVE");
    if(lic === "active") items = items.filter(u => u.license_status === "ACTIVE");
  }
  items.forEach(u => S.ulist.set(u.user_no, u));
  S.users = items;
  const cnt = $("u-count");
  if(cnt) cnt.textContent = '共 ' + items.length + ' 人' + (r.total && r.total > (r.items || []).length ? '（服务器返回 ' + r.items.length + ' 条，可缩小筛选范围）' : "");
  t.set(items);
  return items;
}
async function loadParents(t, f){
  const r = await api("/parent/list", { query:{ org_code: f.org_code, q: f.q, limit: 1000 } });
  if(!r || !r.ok){ t.set([]); return null; }
  let items = (r.items || []).slice();
  if(f.status) items = items.filter(u => (u.status || "active") === f.status);
  items.forEach(u => S.ulist.set(u.user_no, u));
  S.users = items;
  const cnt = $("u-count");
  if(cnt){
    const org = f.org_code ? orgName(f.org_code) : (isSuper() ? "全部学校" : "本校");
    cnt.textContent = '共 ' + items.length + ' 个家长账号 · ' + org +
      (items.some(u => !u.org_code) ? "（部分家长还没有学校归属，可用「全部学校」查看）" : "");
  }
  t.set(items);
  return items;
}

function showUser(u){
  const isTeacher = u.role === "user";
  const canLic = isTeacher;
  const body =
    '<div class="section-t">账号</div>' +
    '<dl class="kv">' +
      '<dt>姓名</dt><dd>' + esc(u.real_name || "未填写") +
        ' <button class="btn xs ghost" style="margin-left:8px" data-act="user.name" data-no="' + u.user_no + '">修改</button></dd>' +
      '<dt>手机号</dt><dd class="mono">' + esc(u.phone) + '</dd>' +
      '<dt>用户编号</dt><dd class="mono">' + u.user_no + '</dd>' +
      '<dt>学校</dt><dd>' + esc(u.org_name || u.org_code || "—") + '</dd>' +
      '<dt>状态</dt><dd>' + (u.status === "active" ? '<span class="tag ok">正常</span>' : '<span class="tag danger">已停用</span>') + '</dd>' +
    '</dl>' +
    (isTeacher ?
      '<div class="section-t">授权</div>' +
      '<dl class="kv">' +
        '<dt>授权状态</dt><dd>' + licTag(u) + '</dd>' +
        '<dt>到期时间</dt><dd>' + (u.license_expire_at ? fmtDay(u.license_expire_at) : "—") + '</dd>' +
        '<dt>剩余</dt><dd>' + (u.license_status === "ACTIVE" ? num(u.days_left) + " 天" : '<span style="color:var(--danger)">已过期 ' + Math.abs(num(u.days_left)) + ' 天</span>') + '</dd>' +
        '<dt>最近续期</dt><dd class="muted">' + (u.last_renew_at ? fmt(u.last_renew_at) : "—") + '</dd>' +
      '</dl>' +
      '<div class="section-t">任教</div>' + teachText(u.teaching) :
      '<div class="section-t">孩子</div>' + childrenText(u) +
      '<p class="hint" style="margin-top:8px">家长能看哪些孩子、谁能看，由老师发码绑定；解除绑定请到客户端「家长…」里操作。</p>') +
    '<div class="section-t">最近登录</div>' +
    (u.last_login && u.last_login.at
      ? '<dl class="kv"><dt>时间</dt><dd>' + fmt(u.last_login.at) + '</dd><dt>IP</dt><dd class="mono">' + esc(u.last_login.ip || "—") + '</dd>' +
        '<dt>地点</dt><dd>' + esc(u.last_login.location || "—") + '</dd></dl>'
      : '<div class="muted">该账号还没有登录记录</div>') +
    '<div class="section-t">危险操作</div>' +
    '<div class="danger-zone"><div class="t">谨慎操作</div>' +
      '<div class="hint">停用会立即让其登录失效；重置密码会覆盖原密码。</div>' +
      '<div class="btn-group">' +
        '<button class="btn sm" data-act="user.resetPwd" data-no="' + u.user_no + '">重置密码</button>' +
        '<button class="btn sm" data-act="user.resetCode" data-no="' + u.user_no + '">生成重置码</button>' +
        (u.status === "active"
          ? '<button class="btn sm danger" data-act="user.disable" data-no="' + u.user_no + '">停用账号</button>'
          : '<button class="btn sm" data-act="user.enable" data-no="' + u.user_no + '">恢复启用</button>') +
      '</div></div>';
  const footer =
    '<button class="btn" data-act="user.logs" data-no="' + u.user_no + '">登录记录</button>' +
    '<button class="btn" data-act="user.name" data-no="' + u.user_no + '">改姓名</button>' +
    (isTeacher ? '<button class="btn" data-act="user.teaching" data-no="' + u.user_no + '">改任教</button>' : "") +
    (canLic ? '<button class="btn primary" data-act="user.license" data-no="' + u.user_no + '">改到期</button>' : "");
  drawer({
    title: userName(u),
    sub: '<span class="mono">' + esc(u.phone) + '</span>' + (u.org_name ? " · " + esc(u.org_name) : ""),
    body, footer,
  });
}

/* ============================ 页面：教学权限 ============================ */
let CT = { classes: [], teachers: [], items: [] }, ROLE = { teachers: [], items: [] };
let ROSTER = { items: [], summary: {} };

async function pagePermissions(sub, seq){
  await ensureOrgs();
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  if(!org){
    $("main").innerHTML = pageHd("教学权限", "成绩职务决定能看到哪些成绩，班级任课决定能看到哪些学生。", "") + orgRequired();
    return;
  }
  $("main").innerHTML =
    pageHd("教学权限", esc(orgName(org)) + ' · 同一件事的两个视角：能看哪些成绩、能看哪些学生。',
      '<button class="btn" data-act="refresh">刷新</button>') +
    '<div class="card"><div class="card-hd">' +
      '<div class="seg"><button class="' + (sub === "roles" ? "active" : "") + '" data-act="go" data-to="permissions/roles">成绩职务</button>' +
      '<button class="' + (sub === "classes" ? "active" : "") + '" data-act="go" data-to="permissions/classes">班级任课</button>' +
      '<button class="' + (sub === "rosters" ? "active" : "") + '" data-act="go" data-to="permissions/rosters">班级名册</button></div>' +
      '</div></div>' +
    (sub === "roles" ? rolePanel() : sub === "rosters" ? rosterPanel() : classPanel());
  if(sub === "roles") await loadRoles();
  else if(sub === "rosters") await loadRosters();
  else await loadClasses();
}
function rolePanel(){
  return panel("",
    '<p class="hint" style="margin:0 0 12px">备课组长看本年级本科目全部班级；年级教学干事看本年级全部科目；教务干事看全校。普通老师默认只看自己任教的班级。</p>' +
    '<div class="toolbar">' +
      '<div class="field wide"><label>老师</label><select id="sr-user" style="min-width:200px"></select></div>' +
      '<div class="field wide"><label>职务</label><select id="sr-role" style="min-width:240px">' +
        Object.keys(ROLE_TEXT).map(k => '<option value="' + k + '">' + esc(ROLE_TEXT[k]) + '</option>').join("") + '</select></div>' +
      '<div class="field"><label>年级</label><select id="sr-grade"><option value="">（全部）</option>' +
        GRADES.map(g => '<option>' + g + '</option>').join("") + '</select></div>' +
      '<div class="field"><label>科目</label><select id="sr-subject"><option value="">（全部）</option>' +
        SUBJECTS.map(x => '<option>' + x + '</option>').join("") + '</select></div>' +
      '<button class="btn primary" data-act="role.grant">授予</button>' +
    '</div>' +
    '<div id="sr-status" class="hint" style="margin:12px 0 4px"></div>' +
    '<div id="sr-table"></div>', "", {});
}
const ROLE_TEXT = {
  subject_lead: "备课组长（本年级本科目全部班级）",
  grade_admin: "年级教学干事（本年级全部科目）",
  school_admin: "教务干事（全校全部年级/科目）",
};
async function loadRoles(){
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  const r = await api("/score/roles", { query:{ org_code: org } });
  const t = mountTable("roles", "sr-table", {
    rowKey: r0 => r0.user_no + "|" + r0.role + "|" + (r0.grade || "") + "|" + (r0.subject || ""),
    columns: [
      { key:"name", label:"老师", sortable:true, sortVal: r0 => r0.name || ("账号 " + r0.user_no), render: r0 => '<div class="cell-main">' + esc(r0.name || ("账号 " + r0.user_no)) + '</div><div class="cell-sub mono">' + r0.user_no + '</div>' },
      { key:"role_label", label:"职务", render: r0 => '<span class="tag info">' + esc(r0.role_label) + '</span>' },
      { key:"grade", label:"年级", render: r0 => esc(r0.grade) || '<span class="muted">—</span>' },
      { key:"subject", label:"科目", render: r0 => esc(r0.subject) || '<span class="muted">—</span>' },
      { key:"created_at", label:"授予时间", sortable:true, render: r0 => '<span class="muted">' + fmt(r0.created_at) + '</span>' },
      { key:"ops", label:"", align:"right", render: r0 => '<button class="btn sm danger" data-act="role.revoke" data-key="' + esc(r0.user_no + "|" + r0.role + "|" + (r0.grade || "") + "|" + (r0.subject || "")) + '">收回</button>' },
    ],
    emptyTitle:"还没有设置成绩职务",
    emptyDesc:"普通老师默认权限就够用；需要跨班查看时再授予。",
  });
  if(!r || !r.ok){ t.set([]); return; }
  ROLE = { teachers: r.teachers || [], items: r.items || [] };
  const sel = $("sr-user");
  if(sel){
    const cur = sel.value;
    sel.innerHTML = ROLE.teachers.length
      ? ROLE.teachers.map(x => '<option value="' + x.user_no + '">' + esc(x.name || ("账号 " + x.user_no)) + '</option>').join("")
      : '<option value="">（本单位暂无老师）</option>';
    if(cur) sel.value = cur;
  }
  const st = $("sr-status");
  if(st) st.textContent = '本单位共 ' + ROLE.items.length + ' 项职务';
  t.set(ROLE.items);
  const roleSel = $("sr-role");
  if(roleSel) roleSel.onchange = syncRoleInputs;
  syncRoleInputs();
}
function syncRoleInputs(){
  const role = ($("sr-role") || {}).value || "";
  const g = $("sr-grade"), s = $("sr-subject");
  if(g) g.disabled = role === "school_admin";
  if(s) s.disabled = role === "school_admin" || role === "grade_admin";
}
function classPanel(){
  return panel("",
    '<p class="hint" style="margin:0 0 12px">班主任看本班全科；任课老师只看本班本科目。科目选「班主任（本班全科）」即为班主任。</p>' +
    '<div class="toolbar">' +
      '<div class="field"><label>年级</label><select id="ct-grade"></select></div>' +
      '<div class="field wide"><label>班级</label><select id="ct-class" style="min-width:160px"></select></div>' +
      '<div class="field wide"><label>老师</label><select id="ct-user" style="min-width:170px"></select></div>' +
      '<div class="field wide"><label>科目</label><select id="ct-subject" style="min-width:190px">' +
        '<option value="__head__">班主任（本班全科）</option>' +
        SUBJECTS.map(x => '<option>' + x + '</option>').join("") + '</select></div>' +
      '<button class="btn primary" data-act="ct.add">添加</button>' +
    '</div>' +
    '<div id="ct-status" class="hint" style="margin:12px 0 4px"></div>' +
    '<div id="ct-table"></div>', "", {});
}
async function loadClasses(){
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  const r = await api("/score/class_teachers", { query:{ org_code: org } });
  const t = mountTable("classes", "ct-table", {
    rowKey: r0 => r0.class_id + "|" + r0.user_no + "|" + (r0.subject || ""),
    columns: [
      { key:"grade", label:"年级", sortable:true },
      { key:"class_name", label:"班级", sortable:true, render: r0 => '<span class="cell-main">' + esc(r0.class_name) + '</span>' },
      { key:"subject", label:"科目", render: r0 => r0.is_head ? '<span class="tag info">班主任（全科）</span>' : esc(r0.subject) },
      { key:"name", label:"老师", render: r0 => '<div class="cell-main">' + esc(r0.name || ("账号 " + r0.user_no)) + '</div><div class="cell-sub mono">' + r0.user_no + '</div>' },
      { key:"created_at", label:"设置时间", sortable:true, render: r0 => '<span class="muted">' + fmt(r0.created_at) + '</span>' },
      { key:"ops", label:"", align:"right", render: r0 => '<button class="btn sm danger" data-act="ct.remove" data-key="' + esc(r0.class_id + "|" + r0.user_no + "|" + (r0.subject || "")) + '">移除</button>' },
    ],
    emptyTitle:"还没有设置班级任课",
    emptyDesc:"先选年级和班级，把老师与科目对上，家长侧才能按科目看到成绩。",
  });
  if(!r || !r.ok){ t.set([]); return; }
  CT = { classes: r.classes || [], teachers: r.teachers || [], items: r.items || [] };
  const grades = [...new Set(CT.classes.map(c => c.grade).filter(Boolean))];
  const gEl = $("ct-grade");
  if(gEl){
    const cur = gEl.value;
    gEl.innerHTML = (grades.length ? grades : GRADES).map(g => '<option value="' + esc(g) + '">' + esc(g) + '</option>').join("");
    if(cur && grades.includes(cur)) gEl.value = cur;
    gEl.onchange = fillClasses;
  }
  const uEl = $("ct-user");
  if(uEl){
    uEl.innerHTML = CT.teachers.length
      ? CT.teachers.map(x => '<option value="' + x.user_no + '">' + esc(x.name || ("账号 " + x.user_no)) + '</option>').join("")
      : '<option value="">（本单位暂无老师）</option>';
  }
  fillClasses();
  const st = $("ct-status");
  if(st) st.textContent = '共 ' + CT.items.length + ' 条任课 · ' + CT.classes.length + ' 个班级';
  t.set(CT.items);
}
function fillClasses(){
  const g = ($("ct-grade") || {}).value || "";
  const sel = $("ct-class");
  if(!sel) return;
  const list = CT.classes.filter(c => !g || c.grade === g);
  sel.innerHTML = list.length
    ? list.map(c => '<option value="' + esc(c.class_id) + '" data-name="' + esc(c.class_name) + '" data-grade="' + esc(c.grade) + '">' + esc(c.class_name) + '</option>').join("")
    : '<option value="">（该年级暂无班级）</option>';
}
function rosterPanel(){
  return panel("",
    '<p class="hint" style="margin:0 0 12px">一个学校的同一个班只有一份名册，同班各科老师共用；平时由班主任维护。这里可以核对并直接修改：保存会写进全校名册，如果同事刚改过会提示版本冲突，不会覆盖；右侧还会列出各老师本地副本与校级名单的差异。</p>' +
    '<div class="hint" id="rs-status" style="margin:0 0 10px"></div>' +
    '<div id="rs-table"></div>', "", {});
}
async function loadRosters(){
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  const r = await api("/roster/list", { query:{ org_code: org } });
  const t = mountTable("rosters", "rs-table", {
    rowKey: r0 => r0.class_id,
    columns: [
      { key:"grade", label:"年级", sortable:true, render: r0 => esc(r0.grade) || '<span class="muted">—</span>' },
      { key:"class_name", label:"班级", sortable:true, render: r0 => '<span class="cell-main">' + esc(r0.class_name || r0.class_id) + '</span>' },
      { key:"student_count", label:"学生数", sortable:true, render: r0 => r0.has_roster ? '<strong>' + num(r0.student_count) + '</strong> 人' : '<span class="muted">—</span>' },
      { key:"head_name", label:"班主任", render: r0 => r0.head_name
          ? esc(r0.head_name) + (r0.head_count > 1 ? ' <span class="tag warn">' + r0.head_count + ' 人</span>' : "")
          : '<span class="tag warn">未设置</span>' },
      { key:"version", label:"名册状态", sortable:true, sortVal: r0 => r0.has_roster ? r0.version : -1, render: r0 => (r0.has_roster
          ? '<span class="tag ok">v' + num(r0.version) + '</span> <span class="muted">' + esc(r0.updated_by_name || "") + ' ' + fmt(r0.updated_at) + '</span>'
          : '<span class="tag line">还没有名册</span>') +
          ((r0.key_count || 1) > 1 ? ' <span class="tag warn" title="历史数据里同一个班有多个班级 id，已合并显示">同名 ' + r0.key_count + ' 个班</span>' : "") },
      { key:"diff_total", label:"与老师本地副本", sortable:true, render: r0 => {
          if(!r0.copies.length) return '<span class="muted">没有老师上传过</span>';
          const extra = r0.duplicate_nos && r0.duplicate_nos.length
            ? ' <span class="tag danger">学号重复 ' + r0.duplicate_nos.length + '</span>' : "";
          return (r0.diff_total ? '<span class="tag warn">' + r0.copies.length + ' 份 · 差异 ' + r0.diff_total + ' 处</span>'
            : '<span class="tag ok">' + r0.copies.length + ' 份 · 一致</span>') + extra;
        } },
      { key:"ops", label:"", align:"right", render: r0 => '<button class="btn sm" data-act="roster.edit" data-key="' + esc(r0.class_id) + '">编辑名单</button>' +
          '<button class="btn sm" data-act="roster.view" data-key="' + esc(r0.class_id) + '">查看</button>' },
    ],
    emptyTitle:"还没有班级名册",
    emptyDesc:"老师在电脑端「我的名册」上传后，这里会自动出现；也可以先在「班级任课」里把班建起来。",
    pageSize: 30,
  });
  if(!r || !r.ok){ t.set([]); return; }
  ROSTER = r;
  const s = r.summary || {};
  const st = $("rs-status");
  if(st) st.textContent = '共 ' + num(s.classes) + ' 个班 · 已有校级名册 ' + num(s.with_roster) + ' 个 · 学生 ' + num(s.students)
    + ' 人 · 名册有差异 ' + num(s.diff_classes) + ' 个' + (r.backfilled ? ' · 本次自动补齐 ' + r.backfilled + ' 个班' : '');
  t.set(r.items || []);
}
function rosterChips(students){
  if(!students || !students.length) return '<span class="muted">（空名单）</span>';
  return '<div class="chips">' + students.map(s =>
    '<span class="chip-item">' + esc((s.no ? s.no + " " : "") + (s.name || "")) + '</span>').join("") + '</div>';
}
function showRoster(b){
  const cid = b.dataset.key;
  const r0 = (ROSTER.items || []).find(x => x.class_id === cid);
  if(!r0) return;
  const copies = (r0.copies || []).map(c => {
    const d = c.diff || {};
    const lines = [];
    if(d.added_count) lines.push('<div class="hint">本地多出 ' + d.added_count + ' 人：' + esc((d.added || []).join("、")) + (d.added_count > (d.added || []).length ? "…" : "") + '</div>');
    if(d.missing_count) lines.push('<div class="hint">本地缺少 ' + d.missing_count + ' 人：' + esc((d.missing || []).join("、")) + (d.missing_count > (d.missing || []).length ? "…" : "") + '</div>');
    if(d.changed_count) lines.push('<div class="hint">姓名不一致 ' + d.changed_count + ' 处：' + esc((d.changed || []).join("、")) + '</div>');
    return '<div style="padding:10px 0;border-top:1px solid var(--line)">' +
      '<div class="cell-main">' + esc(c.user_name) + ' <span class="muted">· ' + num(c.student_count) + ' 人</span>' +
      (d.total ? '<span class="tag warn" style="margin-left:8px">差异 ' + d.total + ' 处</span>' : '<span class="tag ok" style="margin-left:8px">与校级一致</span>') + '</div>' +
      (lines.length ? lines.join("") : '<div class="hint">这份本地名册和校级名单一致</div>') + '</div>';
  }).join("");
  drawer({
    title:(r0.class_name || cid) + " · 班级名册",
    sub:esc(r0.grade || "") + (r0.grade ? " · " : "") + (r0.has_roster ? "校级 v" + num(r0.version) : "还没有校级名册")
      + (r0.head_name ? " · 班主任 " + esc(r0.head_name) : " · 未指定班主任"),
    body:
      (r0.duplicate_nos && r0.duplicate_nos.length
        ? '<div class="hint" style="color:var(--danger);margin-bottom:10px">学号重复：' + esc(r0.duplicate_nos.join("、")) + '（同班不能有相同学号，请班主任核对）</div>' : "") +
      '<div style="margin-bottom:6px"><strong>校级名单</strong> <span class="muted">（同班各科老师共用，共 ' + num(r0.student_count) + ' 人' +
        (r0.updated_by_name ? " · 最后修改 " + esc(r0.updated_by_name) : "") + '）</span></div>' +
      '<div style="max-height:46vh;overflow:auto;margin-bottom:14px">' + rosterChips(r0.students) + '</div>' +
      '<div style="margin-bottom:6px"><strong>各老师的本地副本</strong> <span class="muted">（只对比，不自动合并）</span></div>' +
      (copies || '<div class="hint">还没有老师上传过这个班的名册</div>'),
    footer:'<button class="btn" data-act="roster.edit" data-key="' + esc(r0.class_id) + '">编辑名单</button>' +
      '<button class="btn" data-close>关闭</button>',
  });
}

/** 名册文本 ⇄ 结构化：一行一个「学号 姓名」或只写姓名，空格/逗号/Tab 都认（与客户端一致）。 */
function parseRosterLines(text){
  const out = [];
  String(text || "").split(/\r?\n/).forEach(raw => {
    const line = raw.trim();
    if(!line || line.startsWith("#")) return;
    const parts = line.split(/[\s,，;；\t]+/).filter(Boolean);
    if(!parts.length) return;
    const s = parts.length === 1 ? { no:"", name:parts[0] } : { no:parts[0], name:parts.slice(1).join("") };
    if(out.some(x => x.no === s.no && x.name === s.name)) return;
    if(!s.no && !s.name) return;
    out.push(s);
  });
  return out;
}
function rosterLines(students){
  return (students || []).map(s => ((s.no ? s.no + " " : "") + (s.name || "")).trim()).filter(Boolean).join("\n");
}
function rosterErrText(r){
  const e = (r && r.error) || "server_error";
  if(e === "roster_conflict"){
    const who = (r && r.updated_by_name) || "同事";
    return "全校名册已被 " + who + " 改成版本 " + num(r && r.version) + "，本次没有覆盖。刷新后再改一次即可。";
  }
  if(e === "roster_dup_no") return "学号重复：" + (((r || {}).nos || []).join("、") || "同班不能有相同学号");
  if(e === "roster_dup_name") return "有重名且都没填学号：" + (((r || {}).names || []).join("、") || "请补学号");
  if(e === "empty_roster") return "名单不能为空";
  if(e === "readonly") return "没有权限修改这个班的名册";
  if(e === "missing_org") return "请先在上方选择学校";
  return errText(e);
}
function editRoster(cid){
  const r0 = (ROSTER.items || []).find(x => x.class_id === cid);
  if(!r0) return;
  closeDrawer();
  const box = modal({
    title:"编辑班级名册 · " + (r0.class_name || cid),
    width:640,
    sub:(r0.has_roster ? "当前校级 v" + num(r0.version) + " · " + num(r0.student_count) + " 人" : "这个班还没有校级名册，保存后会创建")
      + (r0.head_name ? " · 班主任 " + r0.head_name : " · 未指定班主任"),
    okText:"保存到全校名册",
    body:'<div class="hint" style="margin-bottom:8px">一行一个学生：「学号 姓名」或只写姓名；空格 / 逗号 / Tab 都认，可直接从 Excel 粘贴。</div>' +
      '<textarea id="rs-edit" rows="16" spellcheck="false" style="width:100%;box-sizing:border-box;font-family:ui-monospace,Consolas,monospace;font-size:13px;line-height:1.7;padding:10px;border-radius:8px;border:1px solid var(--line);background:var(--bg);color:var(--fg);resize:vertical"></textarea>' +
      '<div class="hint" id="rs-edit-count" style="margin-top:8px"></div>',
    onOk: async mask => {
      const students = parseRosterLines((mask.querySelector("#rs-edit") || {}).value || "");
      if(!students.length) throw new Error("名单不能为空");
      const r = await api("/roster/class/save", { method:"POST", body:{
        org_code: isSuper() ? S.org : "",
        class_id:(r0.class_ids && r0.class_ids[0]) || r0.class_id,
        class_name: r0.class_name || "",
        base_version: num(r0.version),
        students,
      }});
      if(!r || !r.ok) throw new Error(rosterErrText(r));
      toast("已保存：" + num(r.student_count) + " 人 · 版本 " + num(r.version), "ok");
      loadRosters();
    },
  });
  const ta = box.el.querySelector("#rs-edit");
  const cnt = box.el.querySelector("#rs-edit-count");
  if(ta){
    ta.value = rosterLines(r0.students);
    const paint = () => {
      const n = parseRosterLines(ta.value).length;
      if(cnt) cnt.textContent = '将保存 ' + n + ' 人' + (n === 0 ? '（名单不能为空）' : '');
    };
    ta.addEventListener("input", paint);
    paint();
  }
}

/* ============================ 页面：登录记录 ============================ */
const EV_TEXT = { activate:"激活开通", login:"密码登录", qr_login:"扫码登录", app_open:"打开浏览器" };
function evTag(e){
  const t = EV_TEXT[e] || e || "—";
  if(e === "activate") return '<span class="tag ok">' + t + '</span>';
  if(e === "qr_login") return '<span class="tag info">' + t + '</span>';
  return '<span class="tag line">' + t + '</span>';
}
async function pageLogins(seq){
  await ensureOrgs();
  $("main").innerHTML =
    pageHd("登录记录", "登录、激活、扫码、打开浏览器都会留痕；打开浏览器按设备 6 小时合并一条。", "") +
    panel("筛选", '<div class="toolbar">' +
      (isSuper() ? '<div class="field wide"><label>学校</label><select id="lg-org">' + orgOptions(isSuper() ? S.org : "", "全部学校") + '</select></div>' : "") +
      '<div class="field wide"><label>关键词</label><input id="lg-q" placeholder="手机号 / 姓名" style="width:160px" /></div>' +
      '<div class="field"><label>事件</label><select id="lg-event"><option value="">全部</option>' +
        Object.keys(EV_TEXT).map(k => '<option value="' + k + '">' + EV_TEXT[k] + '</option>').join("") + '</select></div>' +
      '<button class="btn" data-act="logins.search">查询</button>' +
      '</div>' +
      '<div class="hint" id="lg-count" style="margin-top:10px"></div>', "", {}) +
    panel("", '<div id="lg-table"></div>', "", { flush:true });
  const t = mountTable("logins", "lg-table", {
    rowKey: r => (r.at || "") + "|" + r.user_no + "|" + (r.event || ""),
    pageSize: 50,
    columns: [
      { key:"at", label:"时间", sortable:true, render: r => '<div>' + fmt(r.at) + '</div><div class="cell-sub">' + rel(r.at) + '</div>' },
      { key:"real_name", label:"用户", sortable:true, render: r => '<div class="cell-main">' + esc(r.real_name || "—") + '</div><div class="cell-sub mono">' + esc(r.phone || "") + '</div>' },
      { key:"org_code", label:"学校", render: r => esc(r.org_name || r.org_code || "—") },
      { key:"event", label:"事件", render: r => evTag(r.event) },
      { key:"ip", label:"IP", render: r => '<span class="mono">' + esc(r.ip || "—") + '</span>' },
      { key:"location", label:"地点", render: r => esc(r.location || "—") },
      { key:"device_id", label:"设备", render: r => '<span class="mono muted">' + esc(r.device_id || "—") + '</span>' },
      { key:"user_agent", label:"User-Agent", render: r => '<span class="muted" style="font-size:12px" title="' + esc(r.user_agent || "") + '">' + esc((r.user_agent || "—").slice(0, 46)) + ((r.user_agent || "").length > 46 ? "…" : "") + '</span>' },
    ],
    emptyTitle:"暂无登录记录",
    emptyDesc:"有人登录后，这里会按时间倒序出现记录。",
  });
  await loadLogins(t);
}
async function loadLogins(t){
  t = t || S.tables["logins"];
  const q = {
    org_code: ($("lg-org") && $("lg-org").value) || "",
    q: ($("lg-q") && $("lg-q").value.trim()) || "",
    event: ($("lg-event") && $("lg-event").value) || "",
    limit: 500,
  };
  const r = await api("/login/list", { query: q });
  if(!r || !r.ok){ t.set([]); return; }
  const items = r.items || [];
  const cnt = $("lg-count");
  if(cnt) cnt.textContent = '共 ' + (r.total || items.length) + ' 条' + ((r.total || 0) > items.length ? '，显示最近 ' + items.length + ' 条' : "");
  t.set(items);
}

/* ============================ 页面：操作审计 ============================ */
const AUDIT_TEXT = {
  code_generate:"生成授权码", code_disable:"作废授权码",
  org_create:"新建学校", org_update:"修改学校",
  user_set_license:"修改到期时间", user_set_name:"修改姓名", user_set_teaching:"修改任教",
  user_reset_password:"重置密码", user_reset_code:"生成重置码", user_batch_reset_password:"批量重置密码",
  user_set_pwd:"修改密码", "user.disable":"停用账号", "user.enable":"启用账号",
  "user.update":"更新用户", "user.create":"新建用户", "user.renumber":"调整用户编号",
  teacher_unbind:"移除家长绑定", parent_invite:"邀请家人", parent_remove:"移除家人", parent_leave:"家长退出共享",
  score_role_grant:"授予/收回成绩职务", class_teacher_set:"设置班级任课",
  class_teacher_grant:"授予班级任课", class_teacher_revoke:"收回班级任课",
  feature_grant:"功能授权", marking_config:"修改阅卷配置",
  roster_put:"保存班级名册", roster_delete:"删除班级名册",
  parent_report:"家长查看成绩", parent_register:"家长注册",
  score_upload:"上传成绩", exam_create:"新建考试", exam_delete:"删除考试",
  campus_login:"账号登录", campus_logout:"退出登录", campus_activate:"账号激活",
  admin_login:"管理员登录", admin_logout:"管理员退出",
  admin_score_role_grant:"授予成绩职务", admin_class_teacher_grant:"授予班级任课", admin_class_teacher_revoke:"收回班级任课",
};
const DETAIL_KEY = {
  user_no:"用户", days:"天数", expire_at:"到期", org_code:"学校", code:"授权码", batch_no:"批次",
  student_key:"学生", target:"对象", role:"职务", grade:"年级", subject:"科目", class_name:"班级",
  count:"数量", enabled:"启用", feature_code:"功能", ip:"IP", password:"密码", add_days:"增加天数",
  account:"账号", phone:"手机号", exams:"场次", class_id:"班级ID", teacher:"老师",
};
function auditText(action){ return AUDIT_TEXT[action] || action || "操作"; }
function auditActor(a){
  const v = String(a || "");
  const m = v.match(/^user:(\d+)$/);
  if(m){
    const u = S.ulist.get(Number(m[1]));
    return u ? userName(u) : "用户 " + m[1];
  }
  if(v.startsWith("admin:")) return "管理员 " + v.slice(6);
  return v || "系统";
}
const DETAIL_VALUE = { active:"启用", disabled:"停用", true:"是", false:"否", "":"—" };
function auditDetail(s){
  const v = String(s || "").trim();
  if(!v) return '<span class="muted">—</span>';
  try{
    const o = JSON.parse(v);
    const parts = Object.keys(o).map(k => {
      let val = o[k];
      if(typeof val === "boolean") val = val ? "是" : "否";
      else if(typeof val === "string" && DETAIL_VALUE[val] != null) val = DETAIL_VALUE[val];
      // 审计详情里可能带密码字段，一律打码
      if(/pass(word)?|pwd/i.test(k)) val = "••••••";
      return '<span class="chip-item">' + esc(DETAIL_KEY[k] || k) + '：' + esc(String(val)) + '</span>';
    });
    return '<div class="chips">' + parts.join("") + '</div>';
  }catch(e){
    return '<span class="mono muted" style="font-size:12px">' + esc(v) + '</span>';
  }
}
async function pageAudit(seq){
  $("main").innerHTML =
    pageHd("操作审计", "谁在什么时候改了什么，都会留痕。", "") +
    panel("筛选", '<div class="toolbar">' +
      '<div class="field wide"><label>动作</label><select id="au-action"><option value="">全部</option>' +
        Object.keys(AUDIT_TEXT).map(k => '<option value="' + k + '">' + esc(AUDIT_TEXT[k]) + '</option>').join("") + '</select></div>' +
      '<div class="field wide"><label>关键词</label><input id="au-q" placeholder="操作人 / 详情" style="width:170px" /></div>' +
      '<button class="btn" data-act="audit.search">查询</button>' +
      '</div>', "", {}) +
    panel("", '<div id="au-table"></div>', "", { flush:true });
  const t = mountTable("audit", "au-table", {
    rowKey: r => (r.at || r.created_at || "") + "|" + (r.actor || "") + "|" + (r.action || "") + "|" + (r.detail || ""),
    pageSize: 30,
    columns: [
      { key:"at", label:"时间", sortable:true, sortVal: r => r.at || r.created_at, render: r => '<div>' + fmt(r.at || r.created_at) + '</div><div class="cell-sub">' + rel(r.at || r.created_at) + '</div>' },
      { key:"actor", label:"操作人", render: r => esc(r.actor_label || auditActor(r.actor)) },
      { key:"ip", label:"IP", render: r => '<span class="mono muted">' + esc(r.ip || "—") + '</span>' },
      { key:"action", label:"动作", render: r => '<span class="tag line">' + esc(auditText(r.action)) + '</span>' },
      { key:"detail", label:"详情", render: r => auditDetail(r.detail || r.detail_json) },
    ],
    emptyTitle:"暂无审计记录",
    emptyDesc:"生成授权码、修改到期、停用账号等写操作都会记在这里。",
  });
  await loadAudit(t);
}
async function loadAudit(t){
  t = t || S.tables["audit"];
  const r = await api("/audit/list", { query:{
    action: ($("au-action") && $("au-action").value) || "",
    q: ($("au-q") && $("au-q").value.trim()) || "",
    limit: 500,
  }});
  if(!r || !r.ok){ t.set([]); return; }
  t.set(r.items || r.rows || r.logs || []);
}

/* ============================ 页面：管理员 ============================ */
async function pageAdmins(seq){
  await ensureOrgs();
  $("main").innerHTML =
    pageHd("管理员", "超级管理员可管理全部学校；学校管理员只能管自己学校。",
      '<button class="btn primary" data-act="admin.create">新建管理员</button>') +
    panel("管理员列表", '<div id="ad-table"></div>', "", { flush:true });
  const t = mountTable("admins", "ad-table", {
    rowKey: r => r.user_no,
    columns: [
      { key:"phone", label:"手机号", sortable:true, render: r => '<span class="mono">' + esc(r.phone) + '</span>' },
      { key:"real_name", label:"姓名", sortable:true, render: r => esc(r.real_name || '<span class="muted">未填写</span>') },
      { key:"role", label:"角色", render: r => r.role === "superadmin" ? '<span class="tag info">超级管理员</span>' : '<span class="tag line">学校管理员</span>' },
      { key:"org", label:"归属学校", render: r => esc(r.admin_org_name || r.admin_org_code || "全部") },
      { key:"status", label:"状态", render: r => r.status === "active" ? '<span class="tag ok">正常</span>' : '<span class="tag danger">停用</span>' },
      { key:"ops", label:"", align:"right", render: r => '<div class="ops">' +
          '<button class="btn sm" data-act="user.resetPwd" data-no="' + r.user_no + '">重置密码</button>' +
          (r.status === "active"
            ? '<button class="btn sm danger" data-act="user.disable" data-no="' + r.user_no + '">停用</button>'
            : '<button class="btn sm" data-act="user.enable" data-no="' + r.user_no + '">启用</button>') + '</div>' },
    ],
    emptyTitle:"还没有管理员",
    emptyDesc:"新建一个学校管理员，把本校老师的账号交给他维护。",
  });
  const r = await api("/user/list", { query:{ limit: 1000 } });
  if(seq !== S.seq) return;
  const items = ((r && r.items) || []).filter(u => u.role === "admin" || u.role === "superadmin");
  items.forEach(u => S.ulist.set(u.user_no, u));
  t.set(items);
}

/* ============================ 页面：功能授权 ============================ */
async function pageFeatures(seq){
  await ensureOrgs();
  const org = isSuper() ? S.org : (S.me.admin_org_code || "");
  if(!org){
    $("main").innerHTML = pageHd("功能授权", "按学校开关功能位。", "") + orgRequired("功能授权按学校配置。");
    return;
  }
  $("main").innerHTML =
    pageHd("功能授权", esc(orgName(org)) + ' · 开关立即生效，客户端下次刷新时读取。',
      isSuper() ? '<div class="field" style="margin:0"><select id="ft-org">' + orgOptions(org) + '</select></div>' : "") +
    panel("功能列表", '<div id="ft-table"></div>', "", { flush:true });
  const t = mountTable("features", "ft-table", {
    rowKey: r => r.code,
    columns: [
      { key:"name", label:"功能", sortable:true, render: r => '<div class="cell-main">' + esc(r.name) + '</div><div class="cell-sub mono">' + esc(r.code) + '</div>' },
      { key:"description", label:"说明", render: r => '<span class="muted">' + esc(r.description || "—") + '</span>' },
      { key:"enabled", label:"状态", render: r => r.enabled ? '<span class="tag ok">已授权</span>' : '<span class="tag mut">未授权</span>' },
      { key:"ops", label:"", align:"right", render: r => isSuper()
          ? '<button class="switch ' + (r.enabled ? "on" : "") + '" data-act="feature.toggle" data-code="' + esc(r.code) + '" data-on="' + (r.enabled ? 1 : 0) + '" aria-label="切换"></button>'
          : '<span class="muted">仅超管可改</span>' },
    ],
    emptyTitle:"暂无功能项",
    emptyDesc:"功能位由服务端注册，未注册时这里为空。",
  });
  const sel = $("ft-org");
  if(sel) sel.onchange = () => {
    S.org = sel.value;
    localStorage.setItem(LS_ORG, S.org);
    renderRoute();
  };
  const r = await api("/feature/list", { query:{ org_code: org } });
  if(seq !== S.seq) return;
  t.set((r && r.features) || []);
}

/* ============================ 页面：阅卷中转 ============================ */
async function pageSettings(seq){
  const r = await api("/marking/config");
  if(seq !== S.seq) return;
  if(!r || !r.ok){ $("main").innerHTML = errorBox(errText(r && r.error)); return; }
  $("main").innerHTML =
    pageHd("阅卷中转", "老师端的阅卷请求经本服务器转发，上游密钥只保存在服务器。", "") +
    panel("上游大模型", '<div class="col" style="max-width:720px">' +
      '<div class="field"><label>接口地址（OpenAI 兼容的 /chat/completions 完整 URL）</label>' +
        '<input id="mk-url" placeholder="https://api.example.com/v1/chat/completions" value="' + esc(r.url || "") + '" /></div>' +
      '<div class="field"><label>模型名（留空则使用客户端传入的模型名）</label>' +
        '<input id="mk-model" placeholder="如 qwen-vl-max / glm-4v / gpt-4o" value="' + esc(r.model || "") + '" /></div>' +
      '<div class="field"><label>API Key（' + (r.key_set ? "已设置 " + esc(r.key_masked) : "尚未设置") + '；留空表示不修改）</label>' +
        '<input id="mk-key" type="password" placeholder="sk-..." autocomplete="off" /></div>' +
      '<div><button class="btn primary" data-act="marking.save">保存</button></div>' +
      '</div>' +
      '<p class="hint" style="margin-top:14px">客户端阅卷端点填 <span class="mono">https://www.novaxingsha.com/api/marking/v1</span>，密钥填老师登录后的 token。</p>', "", {});
}

/* ============================ 页面：辅助 ============================ */
async function ensureOrgs(){
  if(S.orgs.length) return S.orgs;
  const r = await api("/org/list");
  S.orgs = (r && r.ok) ? (r.orgs || []) : [];
  return S.orgs;
}
function findUser(no){ return S.ulist.get(Number(no)); }

/* ============================ 动作 ============================ */
const A = {};

A.refresh = () => renderRoute();
A.go = b => go(b.dataset.to);
A["org.choose"] = b => { S.org = b.dataset.org; localStorage.setItem(LS_ORG, S.org); syncOrgSelect(); renderRoute(); };
A["school.open"] = b => {
  const o = (S.schools || []).find(x => x.org_code === b.dataset.org);
  if(o) showSchool(o);
};
A["school.jump"] = b => { S.org = b.dataset.org; localStorage.setItem(LS_ORG, S.org); syncOrgSelect(); go(b.dataset.to); };
A.theme = () => {
  const cur = document.documentElement.getAttribute("data-theme") === "dark" ? "dark" : "light";
  const next = cur === "dark" ? "light" : "dark";
  document.documentElement.setAttribute("data-theme", next);
  localStorage.setItem(LS_THEME, next);
};
A.logout = () => logout(false);
A.copy = b => copyText(b.dataset.text || "", "已复制");
A["expiring.show"] = () => showExpiring("expiring");
A["expired.show"] = () => showExpiring("expired");
A["alerts.goto"] = () => { const el = document.querySelector(".alerts"); if(el) el.scrollIntoView({ behavior:"smooth", block:"center" }); };

A["org.create"] = () => {
  modal({
    title:"新建学校", okText:"创建", sub:"编码仅含字母数字，会自动转大写，用于授权码前缀与用户归属。",
    body:'<div class="form-grid"><div class="field"><label>单位编码 <span class="req">*</span></label><input id="og-code" placeholder="YZQT" /></div>' +
      '<div class="field full"><label>学校名称 <span class="req">*</span></label><input id="og-name" placeholder="一中泉塘" /></div></div>',
    onOk: async () => {
      const code = ($("og-code").value || "").trim();
      const name = ($("og-name").value || "").trim();
      if(!code || !name) throw new Error("请填写编码与名称");
      const r = await api("/org/create", { method:"POST", body:{ org_code: code, org_name: name } });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      S.orgs = [];
      toast("学校已创建", "ok");
      await ensureOrgs();
      renderRoute();
      return true;
    },
  });
};
A["org.edit"] = b => {
  const code = b.dataset.org;
  const o = S.orgs.find(x => x.org_code === code);
  if(!o) return;
  modal({
    title:"编辑学校", sub: code, okText:"保存",
    body:'<div class="col">' +
      '<div class="field"><label>学校名称</label><input id="og-name" value="' + esc(o.org_name) + '" /></div>' +
      '<div class="field"><label>状态</label><select id="og-status">' +
        '<option value="active"' + (o.status === "active" ? " selected" : "") + '>启用</option>' +
        '<option value="disabled"' + (o.status !== "active" ? " selected" : "") + '>停用</option></select></div></div>',
    onOk: async () => {
      const name = ($("og-name").value || "").trim();
      const status = $("og-status").value;
      if(!name) throw new Error("请填写学校名称");
      const r = await api("/org/update", { method:"POST", body:{ org_code: code, org_name: name, status } });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      S.orgs = [];
      toast("已保存", "ok");
      await ensureOrgs();
      renderRoute();
      return true;
    },
  });
};

/* ---- 授权码 ---- */
A["codes.gen"] = () => {
  const org = isSuper() ? (S.org || "") : (S.me.admin_org_code || "");
  modal({
    title:"生成授权码", okText:"生成", sub:"一码一户，用完即焚；生成后请及时导出或打印。",
    body:'<div class="form-grid">' +
      '<div class="field full"><label>学校 <span class="req">*</span></label><select id="cg-org">' + orgOptions(org, "请选择学校") + '</select></div>' +
      '<div class="field"><label>类型</label><select id="cg-type"><option value="REGISTER">注册码（新用户激活）</option><option value="RENEWAL">续期码（到期延长）</option></select></div>' +
      '<div class="field"><label>有效天数</label><input id="cg-days" type="number" value="365" /></div>' +
      '<div class="field"><label>数量</label><input id="cg-count" type="number" value="20" /></div>' +
      '<div class="field"><label>批次号</label><input id="cg-batch" placeholder="如 2026秋" value="' + esc(defaultBatch()) + '" /></div>' +
      '<div class="field full"><label>码本身的有效期（可空，过期未兑自动作废）</label><input id="cg-exp" type="date" /></div>' +
      '</div>',
    onOk: async () => {
      const orgCode = $("cg-org").value;
      if(!orgCode) throw new Error("请选择学校");
      const r = await api("/code/generate", { method:"POST", body:{
        org_code: orgCode, code_type: $("cg-type").value,
        duration_days: num($("cg-days").value) || 365,
        count: num($("cg-count").value) || 1,
        batch_no: ($("cg-batch").value || "").trim(),
        expire_at: $("cg-exp").value || "",
      }});
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      showCodes(r.codes || [], orgCode, ($("cg-batch").value || "").trim(), num($("cg-days").value) || 365);
      await loadCodes();
      return true;
    },
  });
};
function defaultBatch(){
  const d = new Date();
  return d.getFullYear() + (d.getMonth() < 7 ? "春" : "秋");
}
let lastGenerated = [];
function showCodes(codes, orgCode, batch, days){
  const all = codes.join("\n");
  lastGenerated = codes.map(c => ({ code:c, org_code:orgCode, duration_days:days }));
  drawer({
    title:"已生成 " + codes.length + " 张授权码",
    sub: esc(orgName(orgCode)) + (batch ? " · 批次 " + esc(batch) : "") + " · 有效期 " + days + " 天",
    body:'<div class="hint" style="margin-bottom:10px">把这些码发给老师：客户端「设置 → 校园账号 → 激活」输入手机号、密码与授权码即可开通。</div>' +
      '<div class="mono" style="background:var(--surface-2);border:1px solid var(--line);border-radius:8px;padding:12px;max-height:46vh;overflow:auto;line-height:1.9;font-size:13px">' +
      codes.map(c => '<div>' + esc(c) + '</div>').join("") + '</div>' +
      '<p class="hint" style="margin-top:12px">码卡会排成 A4（每页 10 张，含二维码），打印后裁开分发。</p>',
    footer:'<button class="btn" data-act="codes.copyall" data-codes="' + esc(all) + '">复制全部</button>' +
      '<button class="btn" data-act="codes.printNew">打印码卡</button>' +
      '<button class="btn primary" data-act="codes.export">导出 CSV</button>',
  });
}
A["codes.printNew"] = () => printLicenseCards(lastGenerated);
A["codes.copyall"] = b => copyText(b.dataset.codes || "", "已复制全部授权码");
A["codes.copy"] = b => copyText(b.dataset.code || "", "已复制授权码 " + (b.dataset.code || ""));
A["codes.search"] = () => loadCodes();
A["codes.reset"] = () => {
  ["cd-batch","cd-code"].forEach(id => { const el = $(id); if(el) el.value = ""; });
  const st = $("cd-status"); if(st) st.value = "";
  const org = $("cd-org"); if(org) org.value = "";
  loadCodes();
};
A["codes.disable"] = async b => {
  const code = b.dataset.code;
  const ok = await confirmBox({ title:"作废授权码", text:'作废后该码不能再被兑换：<b class="mono">' + esc(code) + '</b>', okText:"作废", danger:true, requireText: code });
  if(!ok) return;
  const r = await api("/code/disable", { method:"POST", body:{ code } });
  if(!r || !r.ok){ toast("作废失败：" + errText(r && r.error), "err"); return; }
  toast("已作废", "ok");
  loadCodes();
};
A["codes.export"] = async () => {
  if(!S.token){ toast("请先登录", "err"); return; }
  const chk = await api("/auth/info");
  if(!chk || !chk.ok){ toast("登录已过期，请重新登录", "err"); return; }
  const qs = new URLSearchParams();
  const f = codeFilters();
  if(f.org_code) qs.append("org_code", f.org_code);
  if(f.batch_no) qs.append("batch_no", f.batch_no);
  qs.append("status", f.status || "UNUSED");
  qs.append("token", S.token);
  const a = document.createElement("a");
  a.href = API + "/code/export.csv?" + qs.toString();
  a.rel = "noopener"; a.style.display = "none";
  document.body.appendChild(a); a.click();
  setTimeout(() => { try{ a.remove(); }catch(e){} }, 1500);
  toast("已发起导出，请在下载确认框中保存", "ok");
};

/* ---- 授权码二维码 / 码卡打印 ---- */
// 页面里用的是 qrcode-generator（window.qrcode），与家长页同一份库。
function qrDataUrl(text, size){
  try{
    if(typeof window.qrcode !== "function") return "";
    const qr = window.qrcode(0, "M");
    qr.addData(String(text));
    qr.make();
    const cells = qr.getModuleCount() + 8;
    const cell = Math.max(2, Math.round((size || 260) / cells));
    if(typeof qr.createDataURL === "function"){
      const url = qr.createDataURL(cell, 8);
      if(url) return url;
    }
    const tag = qr.createImgTag(cell, 8);
    const m = String(tag).match(/src="([^"]+)"/);
    return m ? m[1] : "";
  }catch(e){ return ""; }
}
async function printLicenseCards(items){
  const list = (items || []).filter(Boolean);
  if(!list.length){ toast("没有可打印的授权码", "warn"); return; }
  if(list.length > 120){ toast("一次最多打印 120 张，请先缩小筛选范围", "err"); return; }
  const win = window.open("", "_blank");
  if(!win){ toast("浏览器拦截了新窗口，请允许弹窗后重试", "err"); return; }
  toast("正在生成码卡（" + list.length + " 张）…");
  const rows = [];
  for(const it of list){
    const code = typeof it === "string" ? it : String(it.code || "");
    const org = typeof it === "string" ? "" : (it.org_name || orgName(it.org_code) || "");
    const days = typeof it === "string" ? "" : (it.duration_days || "");
    rows.push({ code, org, days, qr: await qrDataUrl(code, 220) });
  }
  const cards = rows.map(r =>
    '<div class="card"><div class="qr">' + (r.qr ? '<img src="' + r.qr + '" alt="">' : "") + '</div>' +
    '<div style="min-width:0">' +
      '<div class="school">' + esc(r.org || "Nova 校园版") + '</div>' +
      '<div class="code">' + esc(r.code) + '</div>' +
      '<div class="meta">' + (r.days ? "有效期 " + esc(String(r.days)) + " 天<br>" : "") +
        '客户端 → 设置 → 校园账号 → 激活<br>输入手机号、密码与本授权码</div>' +
      '<div class="foot">扫码可复制授权码 · 一码一户，用完即焚</div>' +
    '</div></div>').join("");
  win.document.open();
  win.document.write('<!doctype html><html><head><meta charset="utf-8"><title>Nova 授权码卡</title><style>' +
    '@page{size:A4;margin:10mm}' +
    'body{margin:0;font-family:"Microsoft YaHei","PingFang SC",sans-serif;color:#111}' +
    '.grid{display:grid;grid-template-columns:1fr 1fr;gap:6mm}' +
    '.card{border:1px dashed #9aa1ab;border-radius:4mm;padding:5mm;display:flex;gap:4mm;height:50mm;box-sizing:border-box;break-inside:avoid}' +
    '.qr{width:32mm;height:32mm;flex:0 0 32mm}' +
    '.qr img{width:100%;height:100%;image-rendering:pixelated}' +
    '.school{font-size:10.5pt;color:#444;margin-bottom:1mm}' +
    '.code{font-family:Consolas,Menlo,monospace;font-size:16pt;font-weight:700;letter-spacing:1px;margin-bottom:1.5mm}' +
    '.meta{font-size:8.5pt;color:#555;line-height:1.55}' +
    '.foot{font-size:7.5pt;color:#888;margin-top:2mm}' +
    '</style></head><body><div class="grid">' + cards + '</div>' +
    '<scr' + 'ipt>window.onload=function(){setTimeout(function(){window.print()},350)}</scr' + 'ipt>' +
    '</body></html>');
  win.document.close();
}
A["codes.qr"] = async b => {
  const code = String(b.dataset.code || "");
  if(!code) return;
  const item = (S.codes || []).find(x => x.code === code) || { code };
  const qr = await qrDataUrl(code, 260);
  drawer({
    title:"授权码二维码",
    sub: esc(item.org_name || orgName(item.org_code) || ""),
    body:'<div style="display:flex;flex-direction:column;align-items:center;gap:12px">' +
      (qr ? '<img src="' + qr + '" alt="授权码二维码" style="width:220px;height:220px;border:1px solid var(--line);border-radius:10px;padding:8px;background:#fff" />' : '<div class="empty"><div class="d">二维码生成失败（页面未加载 qrcode.min.js）</div></div>') +
      '<div class="mono" style="font-size:20px;letter-spacing:2px">' + esc(code) + '</div>' +
      '<p class="hint" style="text-align:center;line-height:1.9">老师用手机扫码即可复制这串授权码；<br>在客户端「设置 → 校园账号 → 激活」里输入手机号、密码与它。</p>' +
      '</div>',
    footer:'<button class="btn" data-act="copy" data-text="' + esc(code) + '">复制授权码</button>' +
      '<button class="btn primary" data-act="codes.printOne" data-code="' + esc(code) + '">打印码卡</button>',
  });
};
A["codes.printOne"] = b => {
  const code = String(b.dataset.code || "");
  const item = (S.codes || []).find(x => x.code === code) || { code };
  printLicenseCards([item]);
};
A["codes.print"] = async () => {
  const t = S.tables["codes"];
  const rows = (t ? t.all : (S.codes || [])).filter(x => x.status === "UNUSED");
  if(!rows.length){ toast("当前筛选里没有「未使用」的授权码", "warn"); return; }
  const ok = await confirmBox({
    title:"打印授权码卡", okText:"生成并打印",
    text:'将把当前筛选出的 <b>' + rows.length + '</b> 张「未使用」授权码排成 A4 码卡（每页 10 张）。<br>' +
      '已使用的码不会打印；打印后请裁开分发，整张纸不要拍照发群。',
  });
  if(!ok) return;
  printLicenseCards(rows);
};

/* ---- 账号 ---- */
A["users.search"] = () => loadAccounts();
A["users.reset"] = () => {
  ["u-q"].forEach(id => { const el = $(id); if(el) el.value = ""; });
  ["u-grade","u-subject","u-status","u-lic"].forEach(id => { const el = $(id); if(el) el.value = ""; });
  const org = $("u-org"); if(org) org.value = (isSuper() && !routeId().includes("parents")) ? S.org : "";
  loadAccounts();
};
A["users.clearSel"] = () => { const t = S.tables["accounts"]; if(t){ t.sel.clear(); t.render(); } };
A["user.detail"] = b => { const u = findUser(b.dataset.no); if(u) showUser(u); };
A["usr.more"] = b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  drawer({
    title: userName(u), sub:'<span class="mono">' + esc(u.phone) + '</span>',
    body:'<div class="col">' +
      '<button class="btn" data-act="user.detail" data-no="' + u.user_no + '">查看完整档案</button>' +
      (u.role === "user" ? '<button class="btn" data-act="user.teaching" data-no="' + u.user_no + '">改任教</button>' +
        '<button class="btn" data-act="user.license" data-no="' + u.user_no + '">改到期</button>' : "") +
      '<button class="btn" data-act="user.logs" data-no="' + u.user_no + '">登录记录</button>' +
      '<button class="btn" data-act="user.resetCode" data-no="' + u.user_no + '">生成重置码</button>' +
      '</div>',
    footer:'<button class="btn" data-act="user.resetPwd" data-no="' + u.user_no + '">重置密码</button>' +
      (u.status === "active"
        ? '<button class="btn danger" data-act="user.disable" data-no="' + u.user_no + '">停用</button>'
        : '<button class="btn" data-act="user.enable" data-no="' + u.user_no + '">启用</button>'),
  });
};
A["user.name"] = b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  modal({
    title:"修改姓名", sub:"用于纠错：老师姓名由激活时自填；家长姓名默认取学生姓名，可在这里改正。", okText:"保存", width:420,
    body:'<div class="field"><label>姓名（1-30 个字符）</label><input id="un-name" value="' + esc(u.real_name || "") + '" /></div>',
    onOk: async () => {
      const v = ($("un-name").value || "").trim();
      if(!v) throw new Error("请填写姓名");
      const r = await api("/user/set_name", { method:"POST", body:{ user_no: u.user_no, real_name: v } });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      toast("姓名已更新", "ok");
      refreshAfterMutation();
      return true;
    },
  });
};
A["user.license"] = b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  const today = fmtDay(new Date().toISOString());
  modal({
    title:"修改到期时间", sub: userName(u) + " · 当前 " + (u.license_expire_at ? fmtDay(u.license_expire_at) : "未设置"), okText:"保存",
    body:'<div class="col">' +
      '<div class="field"><label>方式</label><select id="ul-mode">' +
        '<option value="add">在当前到期时间上延长</option><option value="set">直接设为某个日期</option></select></div>' +
      '<div class="field" id="ul-add-wrap"><label>延长天数</label><input id="ul-days" type="number" value="365" /></div>' +
      '<div class="field hidden" id="ul-set-wrap"><label>到期日期</label><input id="ul-date" type="date" value="' + esc(today) + '" /></div>' +
      '<div class="hint">延长会在「当前到期时间」上加天数；已过期的账号会从现在开始重新计算。</div></div>',
    onOk: async () => {
      const mode = $("ul-mode").value;
      const body = { user_no: u.user_no };
      if(mode === "add") body.add_days = num($("ul-days").value) || 0;
      else body.expire_at = $("ul-date").value;
      if(mode === "add" && !body.add_days) throw new Error("请填写延长天数");
      if(mode === "set" && !body.expire_at) throw new Error("请选择到期日期");
      const r = await api("/user/set_license", { method:"POST", body });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      toast("到期时间已更新", "ok");
      closeDrawer();
      refreshAfterMutation();
      return true;
    },
  });
  setTimeout(() => {
    const mode = $("ul-mode");
    if(!mode) return;
    mode.onchange = () => {
      $("ul-add-wrap").classList.toggle("hidden", mode.value !== "add");
      $("ul-set-wrap").classList.toggle("hidden", mode.value !== "set");
    };
  }, 30);
};
A["user.resetPwd"] = b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  modal({
    title:"重置密码", sub:userName(u) + " · 重置后原密码立即失效", okText:"重置", width:460,
    body:'<div class="field"><label>新密码（6-64 位；留空则自动生成）</label><input id="up-pwd" placeholder="留空自动生成随机密码" autocomplete="new-password" /></div>',
    onOk: async () => {
      const p = ($("up-pwd").value || "").trim();
      const r = await api("/user/reset_password", { method:"POST", body:{ user_no: u.user_no, password: p } });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      if(r.auto){
        copyText(r.password, "已重置，随机密码已复制");
        drawer({
          title:"已重置，请转告对方",
          sub:userName(u),
          body:'<div class="field"><label>新密码（只显示这一次）</label>' +
            '<div class="mono" style="font-size:16px;letter-spacing:1px;background:var(--surface-2);border:1px solid var(--line);border-radius:8px;padding:12px">' + esc(r.password) + '</div></div>' +
            '<p class="hint">已自动复制到剪贴板；请通过安全渠道发给本人，并要求其首次登录后自行修改。</p>',
          footer:'<button class="btn primary" data-act="copy" data-text="' + esc(r.password) + '">复制密码</button>',
        });
      } else toast("密码已重置", "ok");
      refreshAfterMutation();
      return true;
    },
  });
};
A["user.resetCode"] = async b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  const r = await api("/user/reset_code", { method:"POST", body:{ user_no: u.user_no } });
  if(!r || !r.ok){ toast("生成失败：" + errText(r && r.error), "err"); return; }
  const secs = r.ttl_sec || 86400;
  const valid = secs >= 3600 ? Math.round(secs / 3600) + " 小时" : Math.round(secs / 60) + " 分钟";
  drawer({
    title:"一次性重置码",
    sub:userName(u) + " · " + valid + "内有效，用一次即废",
    body:'<div class="field"><label>重置码</label>' +
      '<div class="mono" style="font-size:20px;letter-spacing:2px;background:var(--surface-2);border:1px solid var(--line);border-radius:8px;padding:14px;text-align:center">' + esc(r.code) + '</div></div>' +
      '<p class="hint" style="line-height:1.9">请转告对方：打开客户端「设置 → 校园账号 → 忘记密码」，输入 <b>手机号 + 重置码 + 新密码</b> 即可自助修改。</p>',
    footer:'<button class="btn primary" data-act="copy" data-text="' + esc(r.code) + '">复制重置码</button>',
  });
};
A["user.teaching"] = b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  const list = (u.teaching && u.teaching.length) ? u.teaching : [{ grade:"", subject:"" }];
  modal({
    title:"编辑任教", sub:userName(u), okText:"保存", width:520,
    body:'<p class="hint" style="margin:0 0 10px">一门课一行，可跨年级、跨科目；学校由账号归属决定。</p>' +
      '<div id="tg-rows">' + list.map(x => teachRow(x)).join("") + '</div>' +
      '<button class="btn sm" data-act="teach.addRow" type="button">＋ 添加一行</button>',
    onOk: async () => {
      const items = [];
      document.querySelectorAll("#tg-rows .teach-row").forEach(row => {
        const g = row.querySelector(".tg").value;
        const s = row.querySelector(".ts").value;
        if(!g || !s) return;
        if(!items.some(x => x.grade === g && x.subject === s)) items.push({ grade:g, subject:s });
      });
      const r = await api("/user/set_teaching", { method:"POST", body:{ user_no: u.user_no, teaching: items } });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      toast("任教信息已保存", "ok");
      refreshAfterMutation();
      return true;
    },
  });
};
function teachRow(x){
  return '<div class="teach-row" style="display:flex;gap:8px;align-items:center;margin-bottom:8px">' +
    '<select class="tg" style="flex:1"><option value="">选择年级</option>' +
    GRADES.map(g => '<option' + (x.grade === g ? " selected" : "") + '>' + g + '</option>').join("") + '</select>' +
    '<select class="ts" style="flex:1"><option value="">选择科目</option>' +
    SUBJECTS.map(s => '<option' + (x.subject === s ? " selected" : "") + '>' + s + '</option>').join("") + '</select>' +
    '<button class="btn sm danger" type="button" data-act="teach.delRow">移除</button></div>';
}
A["teach.addRow"] = () => {
  const box = $("tg-rows");
  if(box) box.insertAdjacentHTML("beforeend", teachRow({ grade:"", subject:"" }));
};
A["teach.delRow"] = b => { const row = b.closest(".teach-row"); if(row) row.remove(); };
A["user.logs"] = async b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  const r = await api("/user/login_logs", { query:{ user_no: u.user_no, limit: 100 } });
  const items = (r && r.items) || [];
  drawer({
    title:"登录记录", sub:userName(u) + " · 最近 " + items.length + " 条",
    body: items.length
      ? items.map(it => '<div class="row" style="padding:9px 0;border-bottom:1px solid var(--line-2);align-items:flex-start">' +
          '<div class="grow"><div>' + evTag(it.event) + ' <span class="muted" style="font-size:12px">' + esc(it.ip || "") + '</span></div>' +
          '<div class="cell-sub">' + esc(it.location || "—") + ' · ' + esc((it.user_agent || "").slice(0, 40)) + '</div></div>' +
          '<span class="muted" style="font-size:12px;white-space:nowrap">' + fmt(it.at) + '</span></div>').join("")
      : '<div class="empty"><div class="d">暂无登录记录</div></div>',
  });
};
A["user.disable"] = async b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  const ok = await confirmBox({
    title:"停用账号", okText:"停用", danger:true,
    text:'停用 <b>' + esc(userName(u)) + '</b>（' + esc(u.phone) + '）后，对方会立即掉线且无法再登录；数据保留，可随时恢复。',
    requireText: u.phone,
  });
  if(!ok) return;
  const r = await api("/user/disable", { method:"POST", body:{ user_no: u.user_no, disabled:true } });
  if(!r || !r.ok){ toast("停用失败：" + errText(r && r.error), "err"); return; }
  toast("已停用", "ok");
  closeDrawer();
  refreshAfterMutation();
};
A["user.enable"] = async b => {
  const u = findUser(b.dataset.no);
  if(!u) return;
  const r = await api("/user/disable", { method:"POST", body:{ user_no: u.user_no, disabled:false } });
  if(!r || !r.ok){ toast("启用失败：" + errText(r && r.error), "err"); return; }
  toast("已恢复启用", "ok");
  closeDrawer();
  refreshAfterMutation();
};
A["users.disableSel"] = async () => {
  const t = S.tables["accounts"];
  const rows = t ? t.selected() : [];
  if(!rows.length) return;
  const ok = await confirmBox({
    title:"停用所选账号", okText:"停用", danger:true,
    text:'将停用 <b>' + rows.length + '</b> 个账号，其登录会话立即失效；可随时逐个恢复。',
  });
  if(!ok) return;
  let done = 0, fail = 0;
  for(const u of rows){
    const r = await api("/user/disable", { method:"POST", body:{ user_no: u.user_no, disabled:true } });
    r && r.ok ? done++ : fail++;
  }
  toast('已停用 ' + done + ' 个' + (fail ? '，失败 ' + fail + ' 个' : ''), fail ? "warn" : "ok");
  refreshAfterMutation();
};
A["users.enableSel"] = async () => {
  const t = S.tables["accounts"];
  const rows = t ? t.selected() : [];
  if(!rows.length) return;
  let done = 0, fail = 0;
  for(const u of rows){
    const r = await api("/user/disable", { method:"POST", body:{ user_no: u.user_no, disabled:false } });
    r && r.ok ? done++ : fail++;
  }
  toast('已启用 ' + done + ' 个' + (fail ? '，失败 ' + fail + ' 个' : ''), fail ? "warn" : "ok");
  refreshAfterMutation();
};
A["users.batchReset"] = () => {
  const f = userFilters();
  const parts = [f.org_code ? ("学校 " + orgName(f.org_code)) : (isSuper() ? "全部学校" : "本校")];
  if(f.grade) parts.push("年级 " + f.grade);
  if(f.subject) parts.push("科目 " + f.subject);
  if(f.status) parts.push(f.status === "active" ? "正常账号" : "已停用账号");
  if(f.q) parts.push("关键字 " + f.q);
  const scope = parts.join("，");
  modal({
    title:"批量重置密码", okText:"重置",
    sub: scope,
    body:'<div class="field"><label>统一密码（6-64 位）</label><input id="bp-pwd" placeholder="如 hncs123456" /></div>' +
      '<div class="hint">会把<b>当前筛选范围</b>内的教师、家长账号密码统一重置，对方需要重新登录。管理员账号不在范围内。</div>',
    onOk: async () => {
      const p = ($("bp-pwd").value || "").trim();
      if(!p) throw new Error("请填写统一密码");
      const ok = await confirmBox({ title:"确认批量重置", okText:"确认重置", danger:true,
        text:'范围：' + esc(scope) + '<br>统一密码：<b class="mono">' + esc(p) + '</b><br>重置后这些账号的旧登录会立即失效。' });
      if(!ok) return false;
      const r = await api("/user/batch_reset_password", { method:"POST", body: Object.assign({ password: p }, f) });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      toast(r.count ? ('已重置 ' + r.count + ' 个账号') : "该范围内没有可重置的账号", r.count ? "ok" : "warn");
      return true;
    },
  });
};
function refreshAfterMutation(){
  closeDrawer();
  setTimeout(() => renderRoute(), 120);
}

/* ---- 教学权限 ---- */
A["role.grant"] = async () => {
  const uno = num(($("sr-user") || {}).value);
  const role = ($("sr-role") || {}).value || "";
  const grade = ($("sr-grade") || {}).value || "";
  const subject = ($("sr-subject") || {}).value || "";
  if(!uno){ toast("先选一位老师", "err"); return; }
  if(role !== "school_admin" && !grade){ toast("请选择年级", "err"); return; }
  if(role === "subject_lead" && !subject){ toast("请选择科目", "err"); return; }
  const r = await api("/score/roles/grant", { method:"POST", body:{ user_no: uno, role, grade, subject, org_code: isSuper() ? S.org : "" } });
  if(!r || !r.ok){ toast("授予失败：" + errText(r && r.error), "err"); return; }
  toast("已授予", "ok");
  loadRoles();
};
A["role.revoke"] = async b => {
  const parts = (b.dataset.key || "").split("|");
  const uno = num(parts[0]), role = parts[1], grade = parts[2], subject = parts[3];
  const ok = await confirmBox({ title:"收回成绩职务", okText:"收回", danger:true,
    text:'收回后该老师将恢复为普通任教权限。' });
  if(!ok) return;
  const r = await api("/score/roles/grant", { method:"POST", body:{
    user_no: uno, role, grade, subject, action:"revoke", org_code: isSuper() ? S.org : "" } });
  if(!r || !r.ok){ toast("收回失败：" + errText(r && r.error), "err"); return; }
  toast("已收回", "ok");
  loadRoles();
};
A["ct.add"] = async () => {
  const sel = $("ct-class");
  const opt = sel && sel.selectedOptions && sel.selectedOptions[0];
  const uno = num(($("ct-user") || {}).value);
  const sub = ($("ct-subject") || {}).value || "";
  if(!uno){ toast("先选一位老师", "err"); return; }
  if(!opt || !opt.dataset.name){ toast("先选班级", "err"); return; }
  const r = await api("/score/class_teachers/set", { method:"POST", body:{
    user_no: uno, class_id: sel.value, class_name: opt.dataset.name,
    grade: opt.dataset.grade, subject: sub === "__head__" ? "" : sub,
    org_code: isSuper() ? S.org : "" } });
  if(!r || !r.ok){ toast("设置失败：" + errText(r && r.error), "err"); return; }
  toast("已设置", "ok");
  loadClasses();
};
A["ct.remove"] = async b => {
  const parts = (b.dataset.key || "").split("|");
  const cid = parts[0], uno = num(parts[1]), subject = parts[2] || "";
  const item = CT.items.find(x => x.class_id === cid && x.user_no === uno && (x.subject || "") === subject);
  const ok = await confirmBox({ title:"移除任课", okText:"移除", danger:true,
    text:'移除 <b>' + esc(item ? (item.name || ("账号 " + uno)) : ("账号 " + uno)) + '</b> 在 <b>' + esc(item ? item.class_name : "") + '</b> 的「' +
      esc(subject || "班主任") + '」？' });
  if(!ok) return;
  const r = await api("/score/class_teachers/set", { method:"POST", body:{
    user_no: uno, class_id: cid, class_name: item ? item.class_name : "",
    grade: item ? item.grade : "", subject, remove:true, org_code: isSuper() ? S.org : "" } });
  if(!r || !r.ok){ toast("移除失败：" + errText(r && r.error), "err"); return; }
  toast("已移除", "ok");
  loadClasses();
};
A["roster.view"] = showRoster;
A["roster.edit"] = b => editRoster(b.dataset.key);

/* ---- 管理员 ---- */
A["admin.create"] = () => {
  modal({
    title:"新建管理员", okText:"保存",
    sub:"手机号已存在时，会更新该账号的角色与密码。",
    body:'<div class="form-grid">' +
      '<div class="field"><label>手机号 <span class="req">*</span></label><input id="ad-phone" placeholder="13800000000" /></div>' +
      '<div class="field"><label>初始密码 <span class="req">*</span></label><input id="ad-pwd" placeholder="8 位以上含字母数字" autocomplete="new-password" /></div>' +
      '<div class="field"><label>角色</label><select id="ad-role"><option value="admin">学校管理员</option><option value="superadmin">超级管理员</option></select></div>' +
      '<div class="field"><label>归属学校（校管必填）</label><select id="ad-org"><option value="">—</option>' + orgOptions("") + '</select></div>' +
      '</div>',
    onOk: async () => {
      const body = {
        phone: ($("ad-phone").value || "").trim(),
        password: $("ad-pwd").value || "",
        role: $("ad-role").value,
        admin_org_code: $("ad-org").value,
      };
      if(!body.phone || !body.password) throw new Error("请填写手机号与初始密码");
      if(body.role === "admin" && !body.admin_org_code) throw new Error("学校管理员必须选择归属学校");
      const r = await api("/auth/create", { method:"POST", body });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      toast("管理员已保存", "ok");
      renderRoute();
      return true;
    },
  });
};

/* ---- 功能授权 ---- */
A["feature.toggle"] = async b => {
  const on = b.dataset.on === "1";
  const code = b.dataset.code;
  const r = await api("/feature/grant", { method:"POST", body:{
    org_code: isSuper() ? S.org : (S.me.admin_org_code || ""), feature_code: code, enabled: on ? 0 : 1 } });
  if(!r || !r.ok){ toast("操作失败：" + errText(r && r.error), "err"); return; }
  toast(on ? "已取消授权" : "已授权", "ok");
  renderRoute();
};

/* ---- 阅卷中转 ---- */
A["marking.save"] = async () => {
  const body = { url: ($("mk-url").value || "").trim(), model: ($("mk-model").value || "").trim() };
  const k = ($("mk-key").value || "").trim();
  if(k) body.key = k;
  const r = await api("/marking/config", { method:"POST", body });
  if(!r || !r.ok){ toast("保存失败：" + errText(r && r.error), "err"); return; }
  toast("已保存", "ok");
  renderRoute();
};

/* ---- 登录记录 / 审计查询 ---- */
A["logins.search"] = () => loadLogins();
A["audit.search"] = () => loadAudit();

/* ---- 到期名单 ---- */
function showExpiring(kind){
  const data = lastOverview || { expiring:[], expired:[] };
  const rows = kind === "expired" ? data.expired : data.expiring;
  const list = rows.length ? rows.map(u =>
    '<div class="row" style="padding:10px 0;border-bottom:1px solid var(--line-2)">' +
      '<div class="grow"><div class="cell-main">' + esc(userName(u)) + '</div>' +
      '<div class="cell-sub">' + esc(u.org_name || u.org_code || "") + ' · ' + esc(u.phone) + ' · ' + fmtDay(u.license_expire_at) + '</div></div>' +
      '<span class="tag ' + (num(u.days_left) <= 7 ? "warn" : "mut") + '">' + (num(u.days_left) < 0 ? "已过期 " + Math.abs(num(u.days_left)) + " 天" : "剩 " + num(u.days_left) + " 天") + '</span>' +
      '<button class="btn sm" data-act="user.license" data-no="' + u.user_no + '">改到期</button>' +
    '</div>').join("") : '<div class="empty"><div class="d">没有符合条件的账号</div></div>';
  drawer({
    title: kind === "expired" ? "已过期账号" : "30 天内到期",
    sub: "共 " + rows.length + " 个",
    body: list,
  });
}

/* ============================ 同步界面细节 ============================ */
function syncOrgSelect(){
  const sel = $("org-select");
  if(!sel || !isSuper()) return;
  sel.value = S.org || "";
}
function buildOrgSelect(){
  const wrap = $("school-pick");
  const sel = $("org-select");
  if(!isSuper()){ wrap.classList.add("hidden"); return; }
  wrap.classList.remove("hidden");
  sel.innerHTML = '<option value="">全部学校</option>' +
    S.orgs.map(o => '<option value="' + esc(o.org_code) + '">' + esc(o.org_name) + '</option>').join("");
  sel.value = S.org || "";
  sel.onchange = () => {
    S.org = sel.value;
    localStorage.setItem(LS_ORG, S.org);
    renderRoute();
  };
}
async function loadNovaVersion(){
  const el = $("nova-ver");
  if(!el) return;
  try{
    const res = await fetch("/api/nova/update?current=0");
    const d = await res.json();
    const ver = (d && (d.latest_version || d.version)) || "";
    if(ver){
      el.textContent = "Nova " + ver;
      el.title = "Nova 客户端最新版本" + (d.published_at ? " · 发布于 " + fmt(d.published_at) : "");
    }else{
      el.textContent = "Nova 未发布";
      el.title = "服务器尚未登记 Nova 更新版本";
    }
  }catch(e){ el.textContent = "Nova —"; }
}

/* ============================ 启动 ============================ */
async function boot(){
  if(!S.token){ showLogin(); return; }
  const info = await api("/auth/info");
  if(!info || !info.ok){
    S.token = ""; localStorage.removeItem(LS_TOKEN);
    showLogin();
    return;
  }
  S.me = info;
  await ensureOrgs();
  if(!isSuper()) S.org = info.admin_org_code || "";
  else S.org = localStorage.getItem(LS_ORG) || "";
  if(S.org && S.orgs.length && !S.orgs.some(o => o.org_code === S.org)) S.org = "";
  // 只有一所学校时直接选中，避免教学权限/功能授权一进来就让用户再点一次
  if(isSuper() && !S.org && S.orgs.length === 1) S.org = S.orgs[0].org_code;
  $("login").classList.add("hidden");
  $("shell").classList.remove("hidden");
  $("who").textContent = info.is_root ? "服务器超管口令" :
    (info.role === "superadmin" ? "超级管理员 " + (info.phone || "") : (info.admin_org_name || info.admin_org_code || "") + " · 学校管理员");
  buildNav();
  buildOrgSelect();
  loadNovaVersion();
  renderRoute();
}

/* 事件委托 */
document.addEventListener("click", e => {
  const nav = e.target.closest("[data-nav]");
  if(nav){ go(nav.dataset.nav); return; }
  const b = e.target.closest("[data-act]");
  if(!b) return;
  const fn = A[b.dataset.act];
  if(!fn) return;
  e.preventDefault();
  try{ fn(b); }catch(err){ console.error(err); toast((err && err.message) || "操作失败", "err"); }
});
$("lg-btn").addEventListener("click", doLogin);
$("lg-pwd").addEventListener("keydown", e => { if(e.key === "Enter") doLogin(); });
$("lg-acc").addEventListener("keydown", e => { if(e.key === "Enter") $("lg-pwd").focus(); });
$("btn-theme").addEventListener("click", A.theme);
$("btn-logout").addEventListener("click", () => logout(false));
$("btn-pwd").addEventListener("click", () => {
  modal({
    title:"修改密码", okText:"保存", width:460,
    sub:"修改后其它设备的登录会失效，需要重新登录。",
    body:'<div class="col">' +
      '<div class="field"><label>当前密码</label><input id="pw-old" type="password" autocomplete="current-password" /></div>' +
      '<div class="field"><label>新密码（8-64 位，需含字母和数字）</label><input id="pw-new" type="password" autocomplete="new-password" /></div>' +
      '<div class="field"><label>确认新密码</label><input id="pw-new2" type="password" autocomplete="new-password" /></div></div>',
    onOk: async () => {
      const o = $("pw-old").value, n = $("pw-new").value, n2 = $("pw-new2").value;
      if(!o || !n) throw new Error("请填写当前密码和新密码");
      if(n !== n2) throw new Error("两次输入的新密码不一致");
      const r = await api("/auth/change_password", { method:"POST", body:{ old_password: o, new_password: n } });
      if(!r || !r.ok) throw new Error(errText(r && r.error));
      toast("密码已修改", "ok");
      return true;
    },
  });
});
window.addEventListener("hashchange", () => { if(S.me) renderRoute(); });
boot();
})();
