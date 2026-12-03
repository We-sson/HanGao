# FANUC 机器人 MES 通讯与后台 KAREL 部署说明

本目录包含面向 FANUC 控制器（以 **M-20iB/25 + R-30iB / R-30iB Plus** 为例）的后台状态采集 KAREL 程序 `HIGOLD_MES.KL`，与上位机 `Robot_Info_Mes` 采集端及 `RobotSimulator` 三维仿真模型配套使用。

## 1. 所需控制器软件选项

请确认机器人控制器已启用以下选项（通常由集成商在系统订单或 ROBOGUIDE 中确认）：
1. **R648 User Socket Messaging (USM)**（支持 `MSG_CONNECT` / `MSG_DISCO` / `C2:` 客户端标签与 TCP 读写）。
2. **R632 KAREL**（允许编译与运行 `.pc` 后台 KAREL 程序）。

## 2. Host Comm Client Tag (`C2:`) 配置

在示教器依次进入：`MENU` → `SETUP` → `Host Comm` → `SHOW` → `Clients` → 选择 **`C2:`**：

| 参数项 | 推荐配置 | 说明 |
| --- | --- | --- |
| Tag | `C2:` | 与 `HIGOLD_MES.KL` 中 `TAG_NAME` 一致 |
| Protocol Name | `SM` (Socket Messaging) | 必须使用 Socket Messaging |
| Startup State | `START` 或 `UNDEFINE` | KAREL 内会调用 `MSG_CONNECT` 主动发起连接 |
| Server IP / Hostname | `192.168.0.100` | 上位机 `Robot_Info_Mes` 所在 PC 的 IPv4 地址（需与 `SERVER_IP` 常量一致） |
| Port | `6000` | 与上位机“通信设置 → 服务端口”一致 |
| Inactivity Timeout | `0`（禁用超时自动断开） | 由 KAREL 心跳周期（50 ms）与 5 s ACK 超时管理链路 |

> 若修改了上位机 IP、端口或 Client Tag 编号，请同步修改 `HIGOLD_MES.KL` 顶部 `CONST` 区域中的 `TAG_NAME` 与 `SERVER_IP`，重新编译为 `HIGOLD_MES.pc` 后再拷贝到控制器 `MD:` / `FR:`。

## 3. 信号映射与现场可调常量

`HIGOLD_MES.KL` 采用 **GBK（ANSI / CP936）+ CRLF（`\r\n`）** 编码，以便 ROBOGUIDE 内置 KAREL 编辑器正常显示中文注释且不吞行，同时所有可执行代码与协议/日志字符串保持纯 ASCII，顶部集中定义了现场全部可调常量：

| 常量名 | 默认值 | 含义与现场核对要点 |
| --- | --- | --- |
| `TAG_NAME` | `'C2:'` | Host Comm Client Tag 名称 |
| `SERVER_IP` | `'192.168.0.100'` | `MSG_PING` 检测目标（上位机 MES IP） |
| `MES_VISION_MODEL` | `'Mes_Info_Data'` | 协议功能码 |
| `MES_ROBOT_TYPE` | `'FANUC'` | 机器人品牌标识 |
| `MES_PROCESS_NAME` | `'LaserCutting_1'` | 产线工艺标识，必须与上位机 `Robot_Process_Int_Enum` 枚举名完全一致（如 `R_Side_7`、`R_Side_9`、`LaserCutting_1` 等） |
| `UOUT_PROGRUN_NO` | `3` | `UOUT[3]` 程序运行信号（Program Run / `CMDENBL` 对应 UOP 输出） |
| `UOUT_FAULT_NO` | `6` | `UOUT[6]` 系统报警信号（`FAULT`）；仅在与 `DOUT[301]`（AUTO）同时为 ON 时上报 `Error`，与 `旧_HIGOLD_MES.KL` 现场逻辑一致，避免示教器松开使能触发误报警 |
| `DOUT_AUTO_NO` | `301` | `DOUT[301]` 自动模式有效信号（由现场 PMC/BG Logic 映射到 `AUTO`） |
| `WELD_DOUT_NO` | `401` | **`DOUT[401]` 起弧/激光输出**（`Mes_Weld_State`）；现场 `M-20iB/25` 中 `DOUT[1]` 为 `工位启动灯1`（`RACK 48 SLOT 1 PORT 1`），实际 ArcTool 起弧输出 `$AWEPRR[1].$WELD_START` 位于 `DOUT[401]`（`RACK 34 SLOT 1 PORT 1` 即 `FLG[1]`）；同时 `READ_WELD_STATE` 会兜底读取 `$AWEPOR[1].$ARC_ON` 与 `$AWEPOR[1].$WELDING`（不使用会常亮的 `$ARC_ENABLE`） |
| `FLG_STATION_A` ~ `D` | `102 / 112 / 122 / 132` | A/B/C/D 四个工位作业状态标志位 `FLG[102..132]` |
| `FLG_HEARTBEAT` | `1024` | 后台任务心跳标志位 `FLG[1024]` |
| `LOOP_DELAY_MS` | `50` | 主循环发送节拍（50 ms ≈ 20 Hz） |
| `ACK_TIMEOUT_MS` | `5000` | 连续无上位机回执字节的断链重连超时 |
| `RECONNECT_MS` | `2000` | 断线或 Ping/连接失败后的重连退避间隔 |

## 4. KAREL 协议格式（向下兼容）

`HIGOLD_MES.KL` 使用分号 `;` 结尾的 ASCII 文本帧与上位机通信（与 `Roboto_Socket_Library` 对接）：

- **扩展完整帧（15 字段，含焊接开关与 J1～J6 六轴）**：
  ```text
  Mes_Info_Data:FANUC,<Mode>,<Program>,<Process>,<A>,<B>,<C>,<D>,<Weld>,<J1>,<J2>,<J3>,<J4>,<J5>,<J6>;
  ```
  示例：
  ```text
  Mes_Info_Data:FANUC,Run,MAIN,LaserCutting_1,TRUE,FALSE,FALSE,FALSE,TRUE,12.50,-30.25,45.10,0.00,-15.00,60.00;
  ```
- **无轴降级帧（9 字段）**：若 `CURJPOS(0, 0)` 或 `CNV_JPOS_REL` 读取失败，KAREL 自动省略 J1～J6 仅上报前 9 字段（保留焊接状态）。上位机按最新一次有效姿态保持三维显示。
- **历史兼容帧（8 字段）**：上位机完全向下兼容仅含 `Robot..D` 共 8 字段的旧现场程序（同目录保留的 `旧_HIGOLD_MES.KL` 作为原版对照参考）。
- **上位机回执与串口/Socket 读写模式（8 字节小端二进制）**：
  - Byte `0..3`：`IsStatus`（`Int32` LE，`1` = 接收成功，`0` = 被拒绝）
  - Byte `4..7`：`Socket_Polling_Time`（`Int32` LE，单位秒）
  - KAREL 沿用 `旧_HIGOLD_MES.KL` 实测稳定的 `SET_FILE_ATR(myfile, ATR_IA)` + `WRITE myfile(write_data)` 交互发送流，并用 `BYTES_AHEAD` 配合 `rcvbuf : STRING[100]` 分块读取（`READ f(rcvbuf::chunk_len)`，避开 KAREL 不允许独立 `BYTE` 变量的限制）排空 8 字节二进制回执；连续 `ACK_TIMEOUT_MS` 无回执字节或读写失败时自动断链重连。

## 5. 编译与后台自启设置

1. **编译**：在 ROBOGUIDE 或 `ktrans` 命令行中编译：
   ```text
   ktrans HIGOLD_MES.KL
   ```
   生成 `HIGOLD_MES.PC`。程序的代码与字符常量均为纯 ASCII，中文备注采用 **GBK（ANSI / CP936）+ CRLF** 编码（在 ROBOGUIDE 与 Windows 中文系统下可直接正常显示与编译）；当前标识命名已通过 `KTRANS V9.10` / `V9.40` 编译，若现场为 `V8.30` 及更早版本控制器提示 `Id exceeds 12 characters`，按提示将超长常量/变量名缩短至 12 个字符以内即可。
2. **系统变量启用**：程序启动时会自动设置 `$ALM_IF.$ENABLE = TRUE`（用于读取 `$ALM_IF.$CURR_PROG` 当前主程序名）；如控制器开启了后台运行权限，确保 `HIGOLD_MES` 属性中的 `%NOLOCKGROUP`、`%SYSTEM`、`%NOBUSYLAMP` 未被修改。
3. **上电后台自启（Cold Start Auto-Exec）**：
   - 进入 `MENU` → `SETUP` → `Prog Select` 或 `SYSTEM` → `Config` → `Cold start Autoexec program`（`$SHELL_CFG.$AUTO_EXEC`）中填入 `HIGOLD_MES`（注意需在程序运行模式/权限允许下生效）；也可通过主任务或 BG Logic / RUN 指令在开机初始化中启动 `RUN HIGOLD_MES`。
   - 运行期间在示教器 `USER` 屏幕可查看连接状态日志（Ping、Connect、Running、Disconnected），可通过 `FLG[1024]` 监控后台任务是否存活。
4. **ROBOGUIDE 虚拟机联调与起弧信号核对**：
   - 替换控制器中的 `higold_mes.pc` 后，先 **Abort（中止）** 正在运行的 `HIGOLD_MES` 后台任务再重新运行（覆盖 `.pc` 文件不会重启已驻留内存的任务）。
   - 确认示教器 **单步（`STEP`）处于关闭状态**（ArcTool 在 `STEP` 模式下执行 `Weld Start` 会跳过真实起弧）。
   - 确认 **焊接使能（`Weld Enable`）已开启**（`$AWEPOR[1].$ARC_ENABLE = TRUE`）。
   - 由于现场配置了 `$AWSPCR.$ARC_CHECK = TRUE` 且电弧检测 `$AWEPRR[1].$ARC_DETECT` 映射到 `DIN[401]`（`FLG[33]`），在 ROBOGUIDE 虚拟机中需开启 **`MENU` → `TEST CYCLE` → `Arc Weld Simulation`（`$AWSCFG.$TST_CYC_SIM = TRUE`）** 或手动强制 **`DIN[401]`（电弧检测）= `ON`**；否则 `Weld Start` 会因未检测到电弧反馈超时报警（如 `ARC-013`）并自动复位 `DOUT[401]`。

## 6. 上位机配置对照

1. 打开 `Robot_Info_Mes` → **通信设置**：
   - `机器类型` 选择 **`FANUC`**
   - `服务端口` 设为 `6000`（与 `C2:` 一致）
   - 点击 **保存参数** 并重启生效（或直接点击 **开启服务**）。
2. 打开 **仿真设置**：
   - `机器人型号` 选择 **`FANUC M-20iB/25`**，点击 **保存参数**。
3. 本机联调可使用 `Robot_Info_Mes.MotionClient` 模拟发那科六轴报文：
   ```text
   Robot_Info_Mes.MotionClient.exe 6000 20 127.0.0.1 FANUC
   ```
