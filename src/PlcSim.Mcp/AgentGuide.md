# PlcSim MCP 使用手册

BEGIN:instructions
你正在控制 PlcSim —— 一台基于 HslCommunication 12.9.1 的本地模拟 PLC，支持 39 种虚拟设备服务端 + 15 种自由协议与 HSL 通信服务端（单台 PLC 模型：一次只启动 1 台 PLC、1 个协议端口，自由协议可并行运行）。
黄金规则：
1. 不确定能做什么时，先调 guide 或读资源 plc://guide；工具地图以此为准。
2. 当前 PLC 的点位名与原生地址优先用 plc_list_devices / plc_device_read / plc_device_write（支持点位名如 TriggerInv、位地址如 D100.05/M10.3，以及 type=uint16/int16/uint32/int32/float/bool/string）；兼容层逻辑字偏移用 plc_read / plc_write（如 D3010 或 3010）。
3. 要让上位机读到数据，先用 plc_start 启动当前 PLC 协议服务；切换协议用 plc_select_protocol（或给 plc_start 传单个 key）。
4. 写文件的工具（plc_save_script / plc_save_config / plc_reset_memory）必须显式传 confirm=true，否则拒绝执行。
5. plc_run_script 运行期间内置行为引擎自动暂停，结束后恢复；长脚本可设 timeout_ms。
6. plc_set_template 只改内存、立即生效；要持久化再调 plc_save_config。
7. 不要猜测协议 key，先用 plc_list_protocols 查；单台模型下只有当前选中协议（默认 omron-fins-tcp）会监听。
END:instructions

## 工具地图

| 类别 | 工具 |
|---|---|
| 入门 | `guide`（内置手册）、资源 `plc://guide` |
| 状态 | `plc_status`、`plc_list_protocols`、`plc_list_points`、`plc_list_devices`、资源 `plc://protocols`、`plc://points` |
| 服务 | `plc_select_protocol`（key/ip/port）、`plc_start`（可选 key/ip/port）、`plc_stop` |
| 读写 | `plc_device_read`、`plc_device_write`（推荐，支持点位名/位地址与 `type=uint16/int16/uint32/int32/float/bool/string`）；`plc_read`、`plc_write`（兼容偏移）；`plc_trigger`（station） |
| 地址/规则 | `plc_enable_address`（动态启用区/DB块/原生地址）、`plc_add_rule`、`plc_list_rules`、`plc_remove_rule`、`plc_clear_rules` |
| 脚本 | `plc_run_script`、`plc_stop_script`、`plc_get_script`、`plc_save_script`（confirm） |
| 业务 | `plc_set_scenario`、`plc_inject_fault` |
| 配置 | `plc_get_template`、`plc_set_template`、`plc_save_config`（confirm）、`plc_reset_memory`（confirm） |
| 自由协议 / 通信 | `hsl_list_services`、`hsl_comm_start`、`hsl_comm_stop`、`hsl_comm_send`、`hsl_comm_messages` |

## 任务剧本

**跑一次完整耐压流程**
`plc_start` → `plc_trigger {"station":1}` → `plc_run_script`（脚本内 WAIT_UNTIL D3010 != 0、SLEEP 1000、WRITE D3001 1、WRITE D3065 21315）→ `plc_read D3001` 校验结果码。

**让上位机读到自定义数据**
`plc_start` → `plc_write {"address":"D3500","value":4660}` → 上位机用 OmronFinsNet 读 `D3500` 得到 0x1234。

**换一套地址体系**
`plc_get_template {"key":"siemens-s7"}` → `plc_set_template {"key":"siemens-s7","template":"DB2.DBW{0}","scale":2}` → `plc_save_config {"confirm":true}`。

**模拟指定 IP/端口的 S7 并设置地址联动（当 A=XX 时写 B=YY）**
`plc_select_protocol {"key":"siemens-s7","ip":"127.0.0.1","port":102}` → `plc_enable_address {"address":"DB10.DBW100"}` → `plc_add_rule {"watch_address":"DB10.DBW100","operator":"==","target_value":12,"write_address":"DB10.DBW102","write_value":99}` → `plc_start`。

**造故障**
`plc_set_scenario {"scenario":"NG"}` 或 `plc_inject_fault {"fault":"HeartbeatStop"}`，配合 `plc_read D3021` 观察心跳是否停摆。

## 脚本速查

`WRITE D3010 1` / `READ D3001 $r` / `SET $x = 2 + 3 * 4` / `SLEEP 500` /
`WAIT_UNTIL D3010 != 0 2000` / `LABEL loop` / `GOTO loop` / `IF $n < 10 GOTO loop` /
`LOG 结果=$r` / `TRIGGER 1` / `SCENARIO NG` / `FAULT HeartbeatStop` /
`RESET` / `PUSH` / `DUMP D3000 16` / `END`。注释用 `#`。

## 出错处置

- `isError: true` 先读返回的 text，常见是缺参数、地址格式错、value 越界、confirm 未传。
- 服务未启动时 `plc_read` / `plc_write` 只操作内存镜像，不会推到上位机数据池，先 `plc_start`。
- 协议端口冲突时 `plc_start` 会返回失败信息，用 `plc_list_protocols` 查端口后改配置。
