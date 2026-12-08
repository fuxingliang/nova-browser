# 本地大模型「云中转」方案 — 可行性研究

> 状态：**仅研究，未实施**（2026-10-11）
> 目标：让其他地方的电脑也能用上本机 RTX 5090 上的本地大模型，且其他电脑**零安装**（只需在 Nova 里填一个地址）。
> 结论：**技术可行**，且本机与服务器已有的条件让方案比预想简单。

---

## 1. 需求

本机跑着本地大模型（免费、无额度限制），但只能在开了这台机器的地方用。希望：

- 人在别的城市、用别的电脑时，Nova 浏览器也能连回本机模型；
- 其他电脑不装任何东西（不装 SSH、不装驱动、不装客户端）；
- 本机模型服务**不改一行配置**、不加账号体系。

---

## 2. 现有环境

### 2.1 本机（算力所在）

| 项 | 值 |
| --- | --- |
| GPU | RTX 5090 D 32GB + RTX 4070 12GB（`cudaVisibleDevices: "0,1"`） |
| 启动器 | `G:\vllm_5090D`（Node 写的管理台 + 网关） |
| 已加载模型 | `Qwen3.8-Flash-Next`（177B-A10.9B MoE，AD-4.27bpw-Q4_K_M，92.9GB / 33 分片） |
| 引擎 | 跑在 WSL 里的 llama.cpp，**动态端口** |
| 预设文件 | `G:\vllm_5090D\qwen38_preset.json` |
| 网关端口 | **8000**（`VLLM_MODEL_GATEWAY_PORT` 默认 8000） |

关键事实（**不是理所当然，是查证过的**）：

1. **8000 端口不是推理引擎，是 Node 网关。** `launcher/api/routes/gateway.ts` 负责把 OpenAI 兼容请求转发到 WSL 里真正的引擎端口。所以对外只需暴露 8000 一个口，引擎端口浮动不用管。
2. **网关已绑 `0.0.0.0:8000`**（`launcher/api/server.ts` 里 `NOVA_STUDIO_HOST ?? '0.0.0.0'`）。这意味着**不需要改绑定地址**，隧道直接指向 `127.0.0.1:8000` 即可。
3. **网关不校验凭证。** `gateway.ts` 里：请求没带 `Authorization` 时，网关会自动补 `Bearer sk-local`（取自预设 `apiKey`）；全文检索 `401 / 403 / unauthorized` 无匹配。→ 换句话说，任何能连到 8000 的请求都会被照单全收并转发给引擎。

### 2.2 腾讯云服务器（中转）

| 项 | 值 |
| --- | --- |
| 地址 | `110.42.242.125`（SSH 别名 `yx`） |
| 系统 | Ubuntu 6.8.0-94-generic x86_64 |
| 规格 | 2 vCPU / 4GB 内存 / 69G 盘 |
| GPU | **无** |
| 已占用 | Nginx 占 80 + 443；`yunxiang-install` systemd 服务在跑 |
| 已有功能 | `/api/` → 127.0.0.1:9001；`/im/ws` → 127.0.0.1:9002；certbot HTTPS |

**算力搬不上云**（2C4G 无 GPU），所以它只能当中转，不能当算力。这一点决定了整个方案的形态。

### 2.3 SSH 免密（已实测通过）

- `C:\Users\fuxingliang\.ssh\config`：
  ```
  Host yx
      HostName 110.42.242.125
      User root
      IdentityFile ~/.ssh/id_ed25519
      IdentitiesOnly yes
  ```
- `C:\Users\fuxingliang\AppData\Local\YunXiangMingli_admin_gui.json` 里有 `ssh_host` / `ssh_user=root`，**没有密码字段** → 证实走密钥而非密码。
- 实测 `ssh -o BatchMode=yes yx` 免密通过（返回：`OK / Linux 6.8.0-94-generic x86_64 / 2 / Mem 3723MB / NOGPU`）。

→ **不需要再回忆 root 密码**，密钥已可用。

---

## 3. 方案与数据流

```
 其他电脑（任何地方、零安装）
  │  POST http://110.42.242.125/llm/v1/chat/completions
  │  Authorization: Bearer <强随机 token>
  ▼
 腾讯云 :443  Nginx（复用现有站点，只新增一个 location）
  │  ① 校验 Bearer == token，不符 → 401
  │  ② proxy_set_header Authorization "";   ← 关键一步
  │  ③ client_max_body_size 32m / proxy_read_timeout 600s
  │  proxy_pass http://127.0.0.1:18000/;     ← 尾斜杠必须有
  ▼
 反向隧道（SSH，从本机发起）
  │  ssh -R 127.0.0.1:18000:127.0.0.1:8000 yx
  ▼
 本机 5090 → Node 网关 :8000 →（WSL）llama.cpp 引擎
```

方向是**本机主动连服务器**（`-R` 反向转发），不是服务器连本机。好处：本机不需要公网 IP、不需要端口映射、不动路由器。

---

## 4. 唯一必须自己补的一环：鉴权

上文 2.1 第 3 条：网关不校验凭证。如果直接把 8000 暴露出去，**任何能连上的人都能白嫖你的 5090**。

因为不想改网关/引擎的任何配置，所以由 Nginx 当门：

- Nginx 校验 `Authorization` 是否等于我们设的强随机 token，不等就 401；
- 校验通过后**把 `Authorization` 头擦掉**（`proxy_set_header Authorization "";`），让网关照旧自动补 `sk-local`。

> 如果忘了擦：强 token 会一路透传到引擎，而引擎只认 `sk-local` → 401。
> 这一点是整个方案里最容易踩、也最隐蔽的坑。

---

## 5. Nginx 配置要点（新增 location，不动现有规则）

```nginx
location /llm/ {
    # ① 只认强 token，其余一律 401
    if ($http_authorization != "Bearer 换成你自己的强随机token") { return 401; }

    # ② 关键：校验完擦掉凭证，让网关自己补 sk-local
    proxy_set_header Authorization "";

    # ③ 答题卡图 base64 后有好几 MB，Nginx 默认 1m 会 413
    client_max_body_size 32m;

    # ④ 本地大模型判分慢，默认 60s 会 504
    proxy_read_timeout 600s;
    proxy_send_timeout 600s;

    proxy_set_header Host $host;
    proxy_http_version 1.1;

    # ⑤ 尾斜杠必须有：/llm/v1/... → /v1/...
    proxy_pass http://127.0.0.1:18000/;
}
```

清单（逐条都是必踩的坑）：

1. 只**新增** location，不动已有的 `/api/`、`/im/ws`，避免影响 `yunxiang-install`。
2. `proxy_pass` 一定要带**尾斜杠**，否则路径会变成 `/llm/v1/...` 传给网关 → 404。
3. `client_max_body_size 32m`（默认 1m → 413）。
4. `proxy_read_timeout 600s`（默认 60s → 504；大模型判分本来就慢）。
5. 校验后**必须擦 `Authorization`**（见第 4 节）。
6. `-R` 反向转发**默认只绑远端 loopback**，所以**不需要** `GatewayPorts yes`，也不该开。
7. **不需要改腾讯云安全组**，复用已开放的 443。
8. 有域名 + 证书就复用 certbot 的 HTTPS（token 和图片不裸奔）；没有就只能用 `http://110.42.242.125/llm/v1`，此时 token 与答题卡图**明文过公网**，风险自负。

---

## 6. 实施步骤（将来真要动手时按序）

1. **本机起隧道**（先手动验证）：
   ```powershell
   ssh -N -R 127.0.0.1:18000:127.0.0.1:8000 yx
   ```
   在服务器上 `curl http://127.0.0.1:18000/v1/models` 验证是否通了。
2. **服务器加 Nginx location**（第 5 节），`nginx -t && systemctl reload nginx`。
3. **外部验证**：从别的机器
   ```bash
   curl https://<域名>/llm/v1/models -H "Authorization: Bearer <token>"
   ```
   再发一张图试 `chat/completions`。
4. **Nova 里填端点**：`http://110.42.242.125/llm/v1`（或 `https://<域名>/llm/v1`），Key 填强 token。
   → 走「自动阅卷 → 管理模型…」新增一个云端端点即可，无需改代码。
5. **保活**：隧道进程要能断线自愈（`autossh`，或 Windows 计划任务 + `ServerAliveInterval 30` / `ExitOnForwardFailure yes`）；并**关掉本机睡眠**，否则隧道和模型一起断。

---

## 7. 真实约束与风险

| 约束 | 说明 |
| --- | --- |
| 算力搬不上云 | 服务器 2C4G 无 GPU，纯中转。本机必须开机、模型必须加载着。 |
| 单路串行 | 预设 `maxNumSeqs: 1` → **同时只有一路在算**，多台电脑/多个账号会排队。想并发得调这个值并吃显存。 |
| 上行带宽未测 | 答题卡图 base64 后体积不小，上行带宽决定传输耗时。**这是唯一可能让体验变差的硬件项。** |
| 隧道是单点 | 本机重启、断网、休眠都会断；必须做保活。 |
| 凭证强度即全部安全 | 因为网关本身不鉴权，Nginx 那一个 location 就是唯一门锁。token 要够长够随机，且只能放在 Nginx 里。 |

---

## 8. 还没验证的两项

1. **本机上行带宽**（决定图片从其他电脑「上传→本机」的实际耗时）。
2. **跨网真实耗时**（RTT + 图片传输 + 本机 prefill + 推理；需实跑一次才有数）。

其余（免密、端口性质、网关是否鉴权、服务器规格/端口占用）均已实测确认。

---

## 9. 附：本次研究的证据文件

将来要复查时直接看这些：

| 结论 | 证据位置 |
| --- | --- |
| 网关不校验凭证、自动补 `sk-local` | `G:\vllm_5090D\launcher\api\routes\gateway.ts` |
| 网关端口 8000 | `G:\vllm_5090D\launcher\api\services\launcherState.ts:40` |
| 网关绑 `0.0.0.0` | `G:\vllm_5090D\launcher\api\server.ts:12`、`runtime.ts:89` |
| 引擎在 WSL、IP 浮动（有内部兜底） | `G:\vllm_5090D\launcher\api\services\engineNet.ts` |
| 预设参数（端口/`maxNumSeqs`/`apiKey`） | `G:\vllm_5090D\qwen38_preset.json` |
| SSH 免密配置 | `C:\Users\fuxingliang\.ssh\config` |
| 无 SSH 密码（走密钥） | `C:\Users\fuxingliang\AppData\Local\YunXiangMingli_admin_gui.json` |
| 服务器运维细节（Nginx/服务/备份） | `G:\pycharmFiles\SiZhu_BaZi\Bazi_MangPai\yunsichen_mingli\yun_pc\腾讯云服务器.md` |
