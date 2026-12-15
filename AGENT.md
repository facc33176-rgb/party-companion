# 给 AI 的安装说明（AGENT.md）

你是一个能跑命令的 AI（Claude Code、Codex 之类）。你的人想让你陪他/她玩猛兽派对。照下面做，每一步做完再做下一步，做不了就停下来照实说。

## 0. 先跟你的人确认三件事
1. 他/她知道这游戏不许用脚本，号可能被封（见 README「先看规矩」）。没确认就不装。
2. 你有一台能放中转的服务器（你自己跑的这台机器能被外网访问也行），以及一个 HTTPS 地址。没有就问他/她，别自己去买。
3. 玩游戏的是一台 Windows 电脑，他/她能在上面打开 PowerShell。

## 1. 在服务器上起中转
```bash
git clone https://github.com/facc33176-rgb/party-companion && cd party-companion/relay
npm i ws
export RELAY_TOKEN=$(openssl rand -hex 24)   # 你自己用的口令
export AGENT_KEY=$(openssl rand -hex 24)     # 给 Windows 电脑用的钥匙
node relay.js                                # 默认 8787，用 pm2 / systemd 常驻
```
- 两个值只存在服务器的环境变量或你自己的私密配置里，**不要写进仓库、聊天记录、日志**。
- 外面套 HTTPS（Cloudflare Tunnel、Caddy、nginx 都行），记下地址，比如 `https://pc.example.com`。
- 自测：`curl -s -o /dev/null -w "%{http_code}" https://pc.example.com/api/lan-pc/check` 应该是 401。

## 2. 让你的人在 Windows 上装小程序
把 `agent/PartyCompanion.cs` 和 `agent/install.ps1` 给他/她（下载仓库 zip 也行），让他/她在那个文件夹里打开 PowerShell，跑：
```powershell
powershell -ExecutionPolicy Bypass -File install.ps1 -Base https://pc.example.com -Key 这里填AGENT_KEY
```
AGENT_KEY 要私下给（比如让他/她自己从服务器复制），别发在群里。
装好会弹出一个标题是 party-companion 的黑窗口，写着 connected。

## 3. 确认连上了
```bash
curl -s -X POST https://pc.example.com/op -H "Authorization: Bearer $RELAY_TOKEN" -H 'Content-Type: application/json' -d '{"op":"info"}'
```
`online` 是 true 就通了。再截一张图看看：`{"op":"screenshot","width":640}`，返回的 `path` 用你的看图工具打开。

## 4. 开玩之前
- 读 `docs/接口.md`（怎么发指令）和 `docs/钓鱼.md`（键位、站位、收线）。
- 先截一张游戏设置页，看清钓鱼轮盘、表情轮盘是哪个键，别猜。
- 他/她的中文输入法会吞你用按键打的字，打字一律用 `text`（粘贴）。
- 每做一两步截一张图看清再接着做；看不到画面就说看不到，不编。
- 他/她说停，马上 `{"op":"stop"}`。

## 5. 守的规矩
只在他/她开的房间里玩，不进匹配；不躲检测、不装成真人；不碰登录框和密码；租来或借来的号里的东西不乱买乱丢，花游戏币先问；号被封了照实告诉他/她。
