# PlcSim — 基于 HslCommunication 的本地多协议模拟 PLC

用于在没有真实 PLC 的开发机上跑上位机软件测试。上位机**零代码改动**，只把 PLC IP 改成本机地址。

## 支持的协议（HSL 12.9.1 虚拟服务端）

| 适配器 key | 协议 | 默认端口 | 原生地址示例 | 典型设备 |
|---|---|---|---|---|
| `omron-fins-tcp` | 欧姆龙 FINS/TCP | 9600 | `D3000` | NX502-1600 / CJ / CP |
| `modbus-tcp` | Modbus TCP | 502 | `3000` | 汇川 H5U / 台达 / 通用从站 |
| `siemens-s7` | 西门子 S7（虚拟 S7-1200） | 102 | `DB1.DBW0` | S7-1200 / 1500 |
| `melsec-mc` | 三菱 MC Qna-3E | 6000 | `D3000` | Q / iQ-R / FX5U |

四种协议**并行监听**，共享同一份与协议无关的字镜像 `PlcMemory`。新增协议只需实现 `IPlcAdapter` 并在 `AdapterFactory` 注册，行为引擎 / 场景 / 内存镜像都不用改。

## 运行

```bash
cd "F:/PLC DEMO/src/PlcSim"
dotnet run -- --list        # 列出支持的协议
dotnet run -- --selftest    # 4 协议端到端自检（连通 / 客户端读写 / 字节序 / 模拟器写），跑完自动退出
dotnet run -- --smoke       # 业务链路冒烟（触发 -> 1s -> 心跳/结果码/产品码），跑完自动退出
dotnet run                 # 常驻运行，进入交互命令
```

自检通过后，把上位机配置里的 PLC IP 改为 `127.0.0.1`（端口保持不变）即可接入。若上位机配置不可改，用 `netsh` 给本机网卡加 `192.168.250.210/24` 别名 —— **不要接到现场网**，会与真 PLC 撞 IP。

> HslCommunication 12.x 为闭源商业版本，运行需要有效授权；本项目复用现有项目的授权。7.0.1 开源版不含 `OmronFinsServer`，不能用于 FINS 仿真。

## 交互命令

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
  Adapters/Adapters.cs       4 个协议适配器 + 工厂
config/simconfig.json        端口与点位配置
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

`Primary` 指定唯一的上位机写入来源（默认 `omron-fins-tcp`）：输出广播到全部协议，输入只从主协议回读，避免多协议并行时 0 值互相覆盖。

## 已知边界

- 模拟器验证的是**协议连通与业务逻辑**，不模拟 PLC 扫描周期、物理互锁与真实通讯抖动；真实时序竞态仍需真机验证。
- 模拟器日志是开发机测试产物，**不是现场证据**；排查现场问题只认从工控机拷回的日志。
- 结果码点位 `D3001` 同时承担「PLC 给上位机的结果」与上位机回写 `INV_PhotoResult`，模拟器按 PLC 侧推送；若现场两者地址分离，改 `config/simconfig.json` 的 `Points` 即可。
