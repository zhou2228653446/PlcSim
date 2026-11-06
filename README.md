# PlcSim — 基于 HslCommunication 的本地多协议模拟 PLC

用于在没有真实 PLC 的开发机上跑上位机软件测试。上位机**零代码改动**，只把 PLC IP 改成本机地址。

## 支持的协议（HSL 12.9.1 虚拟服务端）

| 适配器 key | 协议 | 默认端口 | 原生地址示例 | 典型设备 |
|---|---|---|---|---|
| `omron-fins-tcp` | 欧姆龙 FINS/TCP | 9600 | `D3000` | NX502-1600 / CJ / CP |
| `modbus-tcp` | Modbus TCP | 502 | `3000` | 汇川 H5U / 台达 / 通用从站 |
| `siemens-s7` | 西门子 S7（虚拟 S7-1200） | 102 | `DB1.DBW0` | S7-1200 / 1500 |
| `melsec-mc` | 三菱 MC Qna-3E | 6000 | `D3000` | Q / iQ-R / FX5U |

四种协议**并行监听**，共享同一份与协议无关的字镜像 `PlcMemory`。

## 全量协议：运行时自动发现

`ProtocolCatalog` 在启动时扫描 `HslCommunication.dll`，把所有**具备数据池 `Read(string,ushort)` / `Write(string,byte[])` 的 `DeviceServer` 非抽象子类**自动注册为 `GenericAdapter`，用反射调用其数据池。HSL 升级新增虚拟设备后，无需改代码即可被识别。当前 12.9.1 共发现 **38 个**（4 个强类型 + 34 个自动发现），按命名空间分四类：

| 分类 | 数量 | 代表 |
|---|---|---|
| PLC | 28 | AB CIP/PCCC、Beckhoff ADS、GE SRTP、Omron CIP/FINS UDP/HostLink、Siemens FetchWrite/PPI、三菱 A3C/FxLinks/FxSerial、松下 Mewtocol、基恩士 Nano、LSis、富士 SPB/SPH、永宏 Fatek、信捷 XinJE、横河 Link、Vigor、Toyopuc、Cimon、DigitronCPL、Memobus TCP、Yokogawa |
| 仪表/规约 | 5 | DLT645、DLT645-1997、DLT698、IEC104、RKC 温控 |
| 机器人 | 1 | FANUC |
| 其他 | 4 | Turck Reader 等 |

`--list` 列出全部 key / 分类 / 默认端口 / 地址示例 / 是否有 TCP 客户端；`--selftest-all` 用隔离端口池 21001+ 逐个起服务、反射读写数据池、并用 HSL 客户端做端到端读写，自动探测各协议真正可用的地址语法（`D100` / `M100` / `A9:0` / `100` / `R100` / `DB1.DBW200` 等）。实测到的地址已写入 `AddressOverrides` 作为默认值。

**启用扩展协议**：在 `config/simconfig.json` 的 `Protocols` 里加任意 `--list` 里的 key 即可，例如：

```json
"omron-fins-udp":      { "Enabled": true, "Port": 9601,  "WordCount": 6000 },
"allen-bradley-pccc":  { "Enabled": true, "Port": 44818, "WordCount": 6000 },
"beckhoff-ads":        { "Enabled": true, "Port": 48898, "WordCount": 6000 }
```

⚠️ 多个协议默认端口可能重复（502 / 2000 / 5000 / 9600 / 44818 各有多家使用），**同时启用时必须为每个实例配不同 Port**；端口冲突时 `Start()` 会报"端口被占用"。串口类协议（HostLink / Mewtocol / PPI / FxSerial 等）需要虚拟串口对，TCP loopback 自检不适用。

## Visual Studio 打开

双击根目录 **`PlcSim.sln`**（传统 `.sln` 格式）即可加载两个项目：

| 项目 | 类型 | 用途 |
|---|---|---|
| `PlcSim.UI` | Avalonia 桌面（WinExe） | **主界面**，建议设为启动项目 |
| `PlcSim` | 控制台 | 命令行自检 / 交互模式，被 UI 与 MCP 共同引用 |
| `PlcSim.Mcp` | 控制台（stdio） | MCP 服务器，供 AI 客户端读写模拟 PLC |

- 右键 `PlcSim.UI` → **设为启动项目** → F5 直接开窗口；`config` 已作为解决方案文件夹加进来，`simconfig.json` 可在 VS 里直接编辑。
- 需要 **.NET 10 SDK**（本机 10.0.300）与能识别 `net10.0` 的 VS 2022 版本；VS 偏旧时终端执行 `dotnet build PlcSim.sln` 等效（Debug / Release 均已验证 0 警告 0 错误）。
- 控制台项目带参数调试：右键项目 → 属性 → 调试 → 命令行参数，填 `--selftest` / `--smoke` / `--selftest-all`。
- `.NET 10` 的 `dotnet new sln` 默认生成 `.slnx`，本项目特意用 `--format sln` 生成传统 `.sln`，避免老版本 VS 打不开。

## 运行

```bash
cd "F:/PLC DEMO"
dotnet run --project src/PlcSim -- --list          # 列出全部 38 个协议
dotnet run --project src/PlcSim -- --selftest      # 4 协议端到端自检，跑完自动退出
dotnet run --project src/PlcSim -- --smoke         # 业务链路冒烟，跑完自动退出
dotnet run --project src/PlcSim -- --selftest-all  # 全部 38 个虚拟服务端能力报告
dotnet run --project src/PlcSim                    # 控制台常驻 + 交互命令

dotnet run --project src/PlcSim.UI                 # Avalonia 桌面 UI
dotnet run --project src/PlcSim.UI -- --headless  # 不弹窗：Headless 加载 XAML、验证绑定与命令
dotnet run --project src/PlcSim.UI -- --vmcheck   # 不弹窗：验证 UI 编排层与业务链路
dotnet run --project src/PlcSim.UI -- --scripttest # 不弹窗：跑脚本并用真实 HSL 客户端验证读写
```

自检通过后，把上位机配置里的 PLC IP 改为 `127.0.0.1`（端口保持不变）即可接入。若上位机配置不可改，用 `netsh` 给本机网卡加 `192.168.250.210/24` 别名 —— **不要接到现场网**，会与真 PLC 撞 IP。

> HslCommunication 12.x 为闭源商业版本，运行需要有效授权；本项目复用现有项目的授权。7.0.1 开源版不含 `OmronFinsServer`，不能用于 FINS 仿真。

## Avalonia 桌面 UI

`src/PlcSim.UI`（Avalonia **11.3.8** / net10.0，项目引用 `PlcSim`），**浅色 Fluent 主题**，窗口 `1280×840`、`MinWidth=1000 / MinHeight=620`，栅格 + ScrollViewer 自适应缩放。

| 区域 | 功能 |
|---|---|
| 顶栏 | 启动 / 停止全部勾选的协议，运行状态 |
| 左侧协议列表 | 38 个协议逐行勾选、**端口可直接编辑**、状态灯；全选 / 全不选 / 仅默认 4 项 |
| 右上 | 场景 `OK/NG/Abnormal/Timeout/StickyNG`、故障 `HeartbeatStop/FreezeOutput/StickyTrigger`、手动触发、推送产品码、复位镜像、清空日志 |
| 右中 Tab1 | 实时点位监视（每 300ms 刷新），点位来自可编辑点位表 |
| 右中 Tab2 | **地址配置**：38 个协议地址模板、12 个内置点位偏移、自定义点位、任意地址手动读写、保存配置 |
| 右中 Tab3 | **行为脚本**：多行编辑、运行/停止、保存/重载/载入示例、运行状态与当前行 |
| 右中 Tab4 | **Agent 活动**：MCP 操作实时跟随、最近写入、跟随开关、活跃状态 |
| 右下 | 运行日志，最新在最上，最多 400 行 |
| 底部 | 协议总数 / 勾选数 / 运行中数 / 心跳 / 场景 / 故障 / 主协议 |

细节：手动触发是**写主协议的数据池**（不是直接改内存镜像），否则会被 100ms 同步循环回读覆盖；窗口关闭时自动停止全部协议，不留后台服务。日志从后台线程经 `Dispatcher.UIThread.Post` 编组，线程安全。

三个无窗口验证（CI/远程可用，不会弹窗、不会留进程）：

```
--headless  XAML 加载 OK：协议行 38，监视点位 12，场景 5，故障 4；命令链路 OK：默认勾选 4 项
--vmcheck   启动=True 运行协议=4 心跳=3 结果码=1 产品码=0x5300 → UI 编排层自检通过
```

> 编译时会打印 Avalonia Accelerate 社区版的 telemetry 提示，只是信息，不影响构建与运行。

## 可编辑地址配置

地址**不写死在代码里**，UI「地址配置」Tab 全部可改：

| 可编辑项 | 格式 | 作用 |
|---|---|---|
| 协议原生地址模板 | `D{0}` / `DB1.DBW{0}` / `A9:{0}` / `{0}` | `{0}` = **逻辑字偏移 × 倍率**；S7 按字节寻址填倍率 2 |
| 倍率 | 1 / 2 | 字偏移→原生地址数值的换算 |
| 内置点位偏移 | 12 项，如 `D3000` | 改数字后行为引擎下一次循环就按新地址读写 |
| 自定义点位 | 名称 + 偏移 + 备注 | 加入变量监视，不参与行为引擎，可删除 |
| 任意地址手动读写 | `D3010` 或 `3010` | 写 0-65535，读回十进制 / 十六进制 |
| 协议端口 / 勾选 | 左侧列表 | 一并保存到 config |

「**立即应用**」不重启服务即时生效（对运行中的适配器直接改 `AddressTemplate` / `AddressScale`）；「**保存配置**」写回 `config/simconfig.json` —— `ResolveConfigPath()` 从输出目录逐级向上找源码配置，VS F5 与 `dotnet run` 都写到工程里的那一份。配置新增两段：

```json
"AddressTemplates": {
  "omron-fins-tcp": { "Template": "D{0}", "Scale": 1 },
  "siemens-s7":     { "Template": "DB1.DBW{0}", "Scale": 2 }
},
"CustomPoints": []
```

默认模板不是硬编码表：`ProtocolDefinition.DeriveFromNative()` 从每个协议已有的默认地址生成函数反推（`DB1.DBW200` → `DB1.DBW{0}` ×2，`A9:100` → `A9:{0}`），所以 HSL 升级新增的虚拟设备也自动带可编辑模板。

无窗口验证（`--headless`，写临时文件不污染工程配置）：

```
模板编辑 OK：D100 -> DB2.DBW200
点位编辑 OK：TriggerInv -> D3500
配置往返 OK：保存=True 模板=True 点位=True
```

## 可编辑行为脚本

`config/plcsim.script` 是纯文本脚本，UI「**脚本**」Tab 可直接编辑，支持运行 / 停止 / 重新载入 / 保存 / 载入内置示例。脚本运行时**内置行为引擎自动暂停**（`BehaviorEngine.Paused`），避免两边抢写同一地址，结束后自动恢复。

零外部依赖的自研 DSL：

| 指令 | 作用 |
|---|---|
| `WRITE D3010 1` | 写统一字镜像，**立刻推到全部运行中协议的数据池**，上位机可读到 |
| `READ D3001 $r` | 优先从主协议数据池回读（上位机刚写入的值）并同步回镜像 |
| `SET $x = 2 + 3 * 4` | 变量运算，表达式支持 `+ - * / % ()`，可引用变量与地址 |
| `SLEEP 500` / `WAIT 500` | 延时（可取消） |
| `WAIT_UNTIL D3010 != 0 2000` | 等待上位机写值，带超时 |
| `LABEL loop` / `GOTO loop` / `IF $n < 10 GOTO loop` | 标签、跳转、条件分支（支持 `> < >= <= == !=`） |
| `LOG 结果=$r` | 日志，支持 `$变量` 插值 |
| `TRIGGER 1` | 模拟上位机写触发（工位号 1-8） |
| `SCENARIO NG` / `FAULT HeartbeatStop` | 切场景 / 注入故障 |
| `RESET` / `PUSH` / `DUMP D3000 16` | 复位镜像 / 推送产品码 / 打印一段字 |
| `END` | 结束 |

语法：地址写 `D3010` 或 `3010`；变量 `$x`；注释 `#`；**10 万步保护**防死循环。脚本在独立 Task 里跑，停止按钮可随时取消。

示例（`config/plcsim.script` 已内置完整流程）：触发 → 等待触发 → 延时 1s → 写结果码/保压/产品码 → 循环自增 PLC 心跳 10 次。

无窗口端到端验证 `--scripttest`：

```
脚本 WRITE D3500 <- 4660 (0x1234) -> 全部协议数据池
上位机客户端读 D3500 = 0x1234，D3501 = 14（期望 4660 / 14）
脚本变量 v = 4660，错误 =
脚本端到端自检通过（未打开窗口）
```

即脚本的写入不是只改内存，而是经 `ScriptWriteWord` 推到 HSL 虚拟服务端数据池，**真实上位机客户端能读回**。

## MCP：让 AI 客户端直接操控模拟 PLC

参考 [DDD_WRITING_HELPER](https://github.com/zhou2228653446/DDD_WRITING_HELPER) 的 `编辑器.Mcp`：**独立工程 `src/PlcSim.Mcp`，不重写任何业务逻辑，全部 ProjectReference 复用 `PlcSim`**，自研 JSON-RPC 2.0 + stdio（本机无 MCP SDK 缓存，零外部依赖也省掉运行时编译风险）。已加入 `PlcSim.sln`。

| 项 | 说明 |
|---|---|
| 传输 | stdio，每行一条 JSON-RPC 2.0；**stdout 只走协议，日志全部走 stderr** |
| 方法 | `initialize` / `ping` / `tools/list` / `tools/call` / `resources/list` / `resources/read` / `shutdown`；通知不回复 |
| 工具 | 20 个，首个是 `guide`；`initialize.instructions` 注入内置手册 `AgentGuide.md`（BEGIN/END:instructions 段落） |
| 资源 | `plc://guide`、`plc://protocols`、`plc://points` |
| 错误码 | -32700 解析 / -32600 无效请求 / -32601 方法不存在 / -32602 参数错 / -32603 内部错 |

工具地图：

| 类别 | 工具 |
|---|---|
| 入门 / 状态 | `guide`、`plc_status`、`plc_list_protocols`、`plc_list_points` |
| 服务 | `plc_start`（可传 keys）、`plc_stop` |
| 读写 | `plc_read`（address/count）、`plc_write`（address/value，推到全部协议数据池）、`plc_trigger` |
| 脚本 | `plc_run_script`、`plc_stop_script`、`plc_get_script`、`plc_save_script` |
| 业务 | `plc_set_scenario`、`plc_inject_fault` |
| 配置 | `plc_get_template`、`plc_set_template`、`plc_save_config`、`plc_reset_memory` |

### 接入

```bash
dotnet run --project src/PlcSim.Mcp -- --print-config   # 输出可直接粘贴的 mcpServers 片段
dotnet run --project src/PlcSim.Mcp -- --selftest        # 协议自检，31 项断言
```

把片段（或 `docs/mcp-config-example.json`）里的 `mcpServers` 一节复制进 Claude Desktop / WorkBuddy / Cursor / Cline 等客户端的 MCP 配置，`command` 指向本机 `PlcSim.Mcp.exe` 绝对路径（JSON 里反斜杠写两个），重启客户端即可。

**不自动写客户端配置文件** —— 那属于你的个人配置目录，改动前需要你显式确认；这里只打印片段由你手动粘贴。

### 安全设计

- 写文件的工具（`plc_save_script` / `plc_save_config` / `plc_reset_memory`）**必须显式传 `confirm=true`**，否则拒绝执行；自检里验证了拒绝路径，不会静默写盘。
- MCP 是独立进程，与 Avalonia UI 各持一份内存镜像；两端同时改同一地址时以后写为准，建议只用一端控制。

### 验证

```
--selftest   通过 31，失败 0
             含：真实 OmronFinsNet 客户端读回 D3500 = 0x1234（MCP 写入 → 协议数据池）
                 脚本变量 v=4660、运行中 S7 模板即时生效、无 confirm 被拒绝
stdio 握手   3 个请求 + 1 个通知 → 恰好 3 行 JSON 响应，通知不回
```

⚠️ 若 VS 里正在运行 `PlcSim.UI`，命令行 `dotnet build PlcSim.sln` 会因 `PlcSim.dll` 被占用而失败（文件被运行中的进程锁定）；关掉运行中的程序或在 VS 内构建即可。单独 `dotnet build src/PlcSim.Mcp/PlcSim.Mcp.csproj` 不受影响。

## Agent 实时跟随（MCP → UI）

MCP 是独立 stdio 进程，UI 是另一个进程，各有自己的内存镜像。用 **append-only JSONL 事件总线** 打通：`config/mcp-events.jsonl`（运行产物，已加入 `.gitignore`）。

- **MCP 侧**：`PlcTools.Call()` 统一包装，每次工具调用写一条 `AgentEvent`（时间、工具、类别、摘要、地址、值、参数/结果、成功与否），`FileShare.ReadWrite` 追加，双进程同时读写不冲突。
- **UI 侧**：`AgentActivityViewModel` 每 **300ms** 按字节位置增量读取（不重复、不丢半行），启动时先载入最近 50 条历史。
- **第 4 个 Tab「Agent 活动」**：实时操作流（时间/工具/类别/摘要/地址/值/结果）、「最近写入」小表、**「跟随 Agent 操作」开关**、状态 `agent 活跃 · 累计 N 次操作`、事件文件路径。事件同时打进主运行日志，前缀 `[agent]`。

「跟随」开关对应参考项目网页版的 MCP 跟随：关闭时暂停刷新但事件仍继续记录，重新开启**从当前位置续读**，不回放堆积的旧事件。

**不自动合并到 UI 内存镜像**：两端各有镜像，自动回写会跟 UI 自己的行为引擎抢写同一地址。事件流里明确显示 agent 写了哪个地址、什么值，属于只读跟随，零副作用。

验证：

```
MCP --selftest   35/35（新增 4 项：事件记录、地址/值、增量读取、分类）
UI  --headless   Agent 跟随：事件 1 条，最近写入 1 条
跨进程实测       3 个 JSON-RPC 请求 → 3 行响应，事件文件新增 2 条
                 （plc_write D3500=4660、plc_run_script）
```

## 按设备独立地址空间（P0 + P1）

此前是全局一份 `PlcMemory ushort[]`（逻辑 D 区）+ 地址模板翻译，所有协议广播同一份数据 —— 对 S7 / AB / Modbus 这些根本没有 D 区的 PLC 不成立。现在改为**每台虚拟 PLC 一个 `PlcDevice`**：

| 组成 | 说明 |
|---|---|
| `PlcAddress` | 区名 + 偏移 + 位 + 类型，保留 `Raw` 原生地址串：`D3000` / `D100.05` / `DB1.DBW6020` / `M100.3` / `A9:100` / `3000`，不再统一套 D 区 |
| `DeviceAddressSpace` | 按区名分区的**独立** `ushort[]`，支持位 / 字节 / 字 / 双字 / REAL / STRING，字节序跟随该协议 |
| `PlcDevice` | 自己的协议通道 + 自己的地址空间 + 自己的 `PointMap`；写入**只推到自己**的协议数据池 |
| `Devices` 配置 | 每设备的 `Protocol` / `Port` / `Areas` / `AddressTemplate` / `Order` / `PointMap` |

`config/simconfig.json` 里已配 3 台：`inv-plc`（欧姆龙 FINS，DM/CIO/WR/HR，D 区）、`s7-plc`（S7，DB1/M/I/Q，`DB1.DBW6020`）、`h5u`（Modbus TCP，Holding/Coil，`3010`）。各自的点位名映射到各自的原生地址。

操作入口：

```
MCP    plc_list_devices / plc_device_read / plc_device_write（device + 点位名或原生地址）
脚本   WRITE h5u:TriggerInv 9
       READ s7-plc:DB1.DBW6020 $x
兼容   plc_read / plc_write、不带前缀的 WRITE D3010 1 保持原行为
```

**向后兼容**：配置里没有 `Devices` 段时自动建一个 `default` 单设备，点位从旧的 `Behavior.Points` 生成（仍是 D 区），旧配置 / 旧脚本 / 旧自检全部照跑。

验证（`PlcSim.Mcp --selftest`，P0+P1 阶段 44/44；P2 后 47/47）：

```
plc_list_devices 返回 3 台设备；S7 用 DB1、Modbus 用 Holding 区
配置里 S7 点位是 DB1.DBW6020 而不是 D 区
写 inv-plc:TriggerInv=7 后，h5u 与 s7-plc 仍为 0  ← 不再广播
位地址 M100.3 可读写
脚本 WRITE h5u:TriggerInv 9 生效
无 Devices 配置时退化为单设备兼容
```

## P2：行为引擎按设备独立运行

- `BehaviorEngine` 新增**设备模式**：每台 `PlcDevice` 一个实例，各自跑心跳 / 触发上升沿 / 1s 延迟 / 结果码 / 产品码，只回读与写自己的协议数据池
- `SimulatorSession` 维护 `_behaviors` 字典，场景 / 故障 / 脚本暂停广播到全部设备；`Behavior` 属性返回主设备实例，保持旧 API 兼容
- 不带设备前缀的脚本写入、旧 `plc_read` / `plc_write` 改为**只写默认设备**（`WriteLegacyWord`），彻底去掉广播
- `AddressTemplate` 降级为「PointMap 未映射地址的格式化兜底」，不再是地址模型

验证（`PlcSim.Mcp --selftest`，**47/47**）：

```
三台设备各自心跳自增（独立行为引擎）
只触发 s7-plc → s7-plc 结果码 1，inv-plc 仍为 0
写 inv-plc 后 h5u / s7-plc 均不受影响
位地址 M100.3 可读写、脚本 device:address 语法可用
无 Devices 配置仍退化为单设备兼容
```

## P3：UI 按设备分组监视

第 5 个 Tab「**设备监视**」：按设备分组列出协议 / 逻辑点位 / **原生地址（各自区，如 `DB1.DBW6020`、`3010`）** / 区名 / 类型 / 实时值，300ms 刷新（当前 32 行）。「地址配置」Tab 已明确标注模板只是兜底。`--headless` 验证 32 行点位含 S7 的 DB1 地址与 h5u 分组。

⚠️ 仍保留的兼容层：全局 `PlcMemory` 只用于旧 UI 变量监视与不带前缀脚本的镜像同步，行为引擎已不再写它。

## 交互命令（控制台）

| 命令 | 作用 |
|---|---|
| `status` | 查看各协议监听状态、当前场景与心跳值 |
| `get <偏移>` | 读统一镜像的字，如 `get 3021` |
| `set <偏移> <值>` | 写统一镜像，如 `set 3010 1` 手动触发 |
| `scenario <名称>` | 切换 `OK` / `NG` / `Abnormal` / `Timeout` / `StickyNG` |
| `inject <故障>` | `None` / `HeartbeatStop` / `FreezeOutput` / `StickyTrigger` |
| `pushcode` | 把产品码区段全量推送到各协议数据池 |
| `quit` | 停止全部服务并退出 |

## 统一点位（config/simconfig.json 可改）

逻辑字偏移来自 HQ-DXX：INV=D3000、DIM=D4000、Mark=D5000，各 515 字。

| 逻辑偏移 | 含义 | 方向 |
|---|---|---|
| 3000 / 3021 / 4013 | 上位机心跳 / PLC 心跳（耐压）/ PLC 心跳（尺寸） | 双向 |
| 3010 / 4006 | 耐压 / 尺寸触发 | 上位机→PLC |
| 3001 / 4001 | 结果（1=OK，2=NG，3=异常 ≤0.02mA） | 上位机↔PLC |
| 3020 / 4012 | 保压 | PLC |
| 3065 / 4057 / 5009+slot×25 | 产品码（STRING[49]，50 字节/元素，字内小端 CDAB） | PLC |

行为引擎复现：500ms 心跳自增 → 触发上升沿 → **延迟 1s** 写产品码 → 写结果码与保压位。耐压每产品只测一次。

## 结构

```
src/PlcSim/
  Program.cs                 宿主 / 自检 / 交互命令
  Core/SimTypes.cs           结果类型、协议枚举、配置模型
  Core/PlcMemory.cs          统一字镜像 + 字节序 + 产品码编码
  Core/IPlcAdapter.cs        适配器契约与基类
  Core/BehaviorEngine.cs     心跳 / 触发 / 场景 / 故障注入
  Core/ProtocolCatalog.cs    运行时自动发现 HSL 全部虚拟服务端 + 客户端/地址规则
  Core/GenericAdapter.cs     通用反射适配器（任意 Server 的数据池读写）
  Core/SimulatorSession.cs   控制台/UI 共用编排层 + 可绑定数据模型
  Core/ScriptEngine.cs       可编辑行为脚本解释器（零外部依赖 DSL）
  Core/AgentActivity.cs      跨进程 JSONL 事件总线（MCP 写 / UI 增量读）
  Adapters/Adapters.cs       4 个强类型协议适配器 + 工厂/注册表
src/PlcSim.UI/
  PlcSim.UI.csproj           Avalonia 11.3.8 + Headless，net10.0
  App.axaml(.cs)             浅色 Fluent 主题
  MainWindow.axaml(.cs)      主窗口布局
  MainViewModel.cs           协议勾选 / 场景 / 地址编辑 / 变量监视 / 日志
  ScriptViewModel.cs         脚本编辑、运行/停止、保存与示例
  AgentActivityViewModel.cs  Agent 操作实时跟随、最近写入、跟随开关
  Program.cs                 桌面入口 + --vmcheck / --headless / --scripttest
src/PlcSim.Mcp/
  Program.cs                 stdio 入口 + --selftest（31 项）+ --print-config
  McpServer.cs               JSON-RPC 2.0 分帧、方法路由、resources
  PlcTools.cs                20 个 MCP 工具，复用 SimulatorSession/ScriptEngine
  AgentGuide.md              内置手册（instructions / guide / plc://guide 同源）
config/simconfig.json        端口、点位、地址模板配置
config/plcsim.script         可编辑行为脚本
docs/mcp-config-example.json MCP 客户端配置片段
```

## 自检实测结论（HSL 12.9.1 / .NET 10，本机跑通）

`--selftest` 用各协议**真实 HSL 客户端** loopback 连虚拟服务端，写 `0x1234` 读回，再由模拟器按声明字节序写 `0x5678` 让客户端读回：

| 协议 | 连通 | 客户端读写 | `Read(1字)` 原始字节 | 模拟器写→客户端读 | 判定 |
|---|---|---|---|---|---|
| 欧姆龙 FINS/TCP | OK | OK | `1234` | OK | length 单位=**字**，大端 |
| Modbus TCP | OK | OK | `1234` | OK | length 单位=**字**，大端 |
| 西门子 S7 | OK | OK | `1234` | OK | length 单位=**字节**，大端 |
| 三菱 MC | OK | OK | `3412` | OK | length 单位=**字**，**小端** |

S7 的 length 单位是字节，已在 `ReadLengthUnit` + `LengthForWords()` 里统一换算，行为引擎不需要关心差异。`--smoke` 实测：心跳 2→6 自增、触发后 1s 结果码 = 1、产品码首字 `0x5300`（'S'，字内小端 CDAB），链路全通。

`--selftest-all` 全量实测：**启动 38/38，通用反射适配器数据池可读写 27/38，端到端读写通过 14/38**，其余 22 个为串口类/仪表规约/需预置 Tag（仅服务端可用），2 个（Fuji SPH 地址语法、FINS UDP 客户端初始化）待适配。端到端通过的扩展协议包括 AB PCCC `A9:100`、Beckhoff ADS `M100`、Siemens FetchWrite `M100`、GE SRTP `R100`、Memobus TCP `100`、信捷/横河/Toyopuc/富士 CST `D100`、Turck Reader `100`。

`Primary` 指定唯一的上位机写入来源（默认 `omron-fins-tcp`）：输出广播到全部协议，输入只从主协议回读，避免多协议并行时 0 值互相覆盖。

## 已知边界

- 模拟器验证的是**协议连通与业务逻辑**，不模拟 PLC 扫描周期、物理互锁与真实通讯抖动；真实时序竞态仍需真机验证。
- 模拟器日志是开发机测试产物，**不是现场证据**；排查现场问题只认从工控机拷回的日志。
- 结果码点位 `D3001` 同时承担「PLC 给上位机的结果」与上位机回写 `INV_PhotoResult`，模拟器按 PLC 侧推送；若现场两者地址分离，改 `config/simconfig.json` 的 `Points` 即可。
