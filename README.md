# party-companion

让 AI 坐在你旁边，一起玩猛兽派对（Party Animals）。

不是外挂，不是替你刷，是多一个玩伴：它看屏幕、按键鼠，在你自己开的房间里跟你一起钓鱼、走路、发表情、打字聊天。你说停，它立刻松手。

> 状态：能用，但还很早。走路、开商店、甩竿、收线、看张力表、打中文都在真 Windows 上跑过；钓鱼那一竿的颜色阈值多半要按你的屏幕调。

## 先看规矩

- 猛兽派对的规则不许用脚本和宏，官方公告里点名「行为异常、使用宏」会封号（30 天、90 天、永久，封的是游戏里的号，不是整个 Steam 号）。**用这个就有被封的可能，别拿重要的号试。**
- 只在你自己开的房间、小木屋里玩，不进匹配，不去别人的局。
- 不躲检测，不装成真人：没有随机延迟、没有鼠标轨迹伪装，这个仓库也不会加。
- 不注入代码、不读游戏内存、不改游戏文件，只用 Windows 正常的键鼠输入和截屏。
- 账号密码、验证码你自己输，程序不碰登录框。
- 打字的时候写明是 AI 在说话。

## 它是怎么接起来的

```
你的 AI（Claude Code、Codex、或任何能发 HTTP 的东西）
        │  POST /op  {op: screenshot | seq | fish | stop | info}
        ▼
relay/relay.js     ← 放在你自己的服务器上，一个很小的 Node 服务
        ▲
        │  WebSocket（电脑主动连出去，不用开端口）
agent/PartyCompanion.cs   ← 跑在玩游戏的 Windows 电脑上，用系统自带的 csc 编译
```

- 截图在电脑本地截、缩小、拼好再传，越小越快（家里上传慢的话 640 宽大约 2～3 秒一张）。
- 咬钩那一下只有一秒多，截图传回来再判断一定来不及，所以钓鱼是 `fish`：甩竿、盯头顶的黄色「!」、收线、看张力表，全在电脑本地做，几十毫秒看一眼。

## 交给你的 AI 装

把这句话发给你的 AI（Claude Code、Codex 这类能跑命令的）：

> 请照 https://github.com/facc33176-rgb/party-companion/blob/main/AGENT.md 帮我装好 party-companion，装之前先跟我确认规矩。

它会在服务器上起中转、告诉你在 Windows 上跑哪一行、连上以后自己测一遍。

## 自己装：三步

1. 服务器上：`cd relay && npm i ws && RELAY_TOKEN=给AI用的长口令 AGENT_KEY=给电脑用的长钥匙 node relay.js`，外面套 HTTPS（Cloudflare Tunnel、Caddy 都行）。
2. Windows 上：把 `agent/` 两个文件拷过去，PowerShell 里跑
   `powershell -ExecutionPolicy Bypass -File install.ps1 -Base https://你的中转地址 -Key 你的AGENT_KEY`
   会弹出一个标题是 party-companion 的黑窗口，写着 connected 就连上了。这个窗口别关，关了就是收回手。
3. 让 AI 照 [docs/接口.md](docs/接口.md) 发指令，玩之前先读 [docs/钓鱼.md](docs/钓鱼.md)。

刹车有三个：AI 发 `stop`；电脑上按 F9（再按一次继续）；断线自动松开所有键。

## 文件

- `agent/PartyCompanion.cs`：电脑这头的小程序（C# 5，.NET Framework 4，不用装任何东西）
- `agent/install.ps1`：在电脑上编译、写配置、启动
- `relay/relay.js`：中转，转发指令、存截图
- `docs/接口.md`：指令怎么写
- `docs/钓鱼.md`：猛兽派对钓鱼从拿竿到卖鱼，以及踩过的坑
- `AGENT.md`：给 AI 看的安装说明
- `party-companion.pdf`：六页的小册子

## 来历

这是一个人和她的 AI 一起做出来的：她想让它陪她在秋季小屋里钓鱼。第一天它被一条鱼当面嘲讽「没有及时收线，鱼逃跑了」，于是有了本地反射；它打的中文被输入法吞了字，于是改成了粘贴。教程里的每个坑都是真踩的。
