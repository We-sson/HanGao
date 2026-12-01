.PROGRAM autostart5.pc() #0;MES后台状态采集与通讯（单程序版）
; *******************************************************************
; Comment:  MES 后台状态采集与通讯主程序（PC5 随系统启动）
; Protocol: Mes_Info_Data:Kawasaki,<Mode>,<Program>,<Process>,<A>,<B>,<C>,<D>,<Weld>,<J1>..<J6>;
; Manual:   AS 语言参考手册 4.1.2 / 6.5 / 6.6 / 9-36 / 9-39；TCPIP 通信功能手册
; Note:     除 ONE 错误陷阱 mes_err_trap 外，全部逻辑合并在本程序内
; *******************************************************************
  ONE mes_err_trap
; -------------------------------------------------------------------
; 现场参数（按上位机与现场修改）
; -------------------------------------------------------------------
  mes_port = 60000
  mes_ip[1] = 192
  mes_ip[2] = 168
  mes_ip[3] = 44
  mes_ip[4] = 1
  mes_tout_open = 5
  mes_tout_send = 2
  mes_tout_recv = 1
  mes_cycle_s = 0.05
  mes_reconn_s = 2
  mes_debug = 0
  mes_ack_max = 5
; -------------------------------------------------------------------
; 协议标识（须与上位机枚举名完全一致）
; -------------------------------------------------------------------
  $mes_type = "Mes_Info_Data"
  $robot_type = "Kawasaki"
  $robot_process = "Panel_Welding_1"
  $robot_programs = "Main"
; -------------------------------------------------------------------
; 状态复位
; -------------------------------------------------------------------
  weld_sig_no = 1
  work_a_state = FALSE
  work_b_state = FALSE
  work_c_state = FALSE
  work_d_state = FALSE
  work_weld_state = FALSE
  mes_sock_id = -1
  mes_sock_cnt = 0
  sock_connt = FALSE
  mes_ack_miss = 0
  mes_ack_status = 0
  FOR .i = 0 TO 5
    mes_jt[.i] = 0
  END
  $mes_tx_buf[0] = ""
  $mes_tx_buf[1] = ""
  $mes_rx_buf[0] = ""
  $mes_send_data = ""
; -------------------------------------------------------------------
; 主循环
; -------------------------------------------------------------------
  WHILE (1) DO
; 未连接：先用 TCP_STATUS 枚举真实句柄，清理本端口残留连接后再建连
    IF sock_connt==FALSE THEN
      mes_sock_cnt = 0
      TCP_STATUS mes_sock_cnt,mes_port_no[0],mes_sock_ids[0],mes_err_cd[0],mes_sub_cd[0],$mes_ip_adrs[0]
      IF mes_sock_cnt>0 THEN
        .cnt = mes_sock_cnt-1
        IF .cnt>7 THEN
          .cnt = 7
        END
        FOR .i = 0 TO .cnt
          .sid = mes_sock_ids[.i]
          IF .sid>=0 THEN
            IF mes_port_no[.i]==mes_port THEN
              TCP_CLOSE .err_cls,.sid
            END
          END
        END
      END
      mes_sock_id = -1
      mes_ack_miss = 0
      TCP_CONNECT mes_sock_id,mes_port,mes_ip[1],mes_tout_open
      IF mes_sock_id<0 THEN
        TYPE "MES通讯连接未建立,Socket_ID=",$ENCODE(mes_sock_id)
        mes_sock_id = -1
      ELSE
        .found = FALSE
        mes_sock_cnt = 0
        TCP_STATUS mes_sock_cnt,mes_port_no[0],mes_sock_ids[0],mes_err_cd[0],mes_sub_cd[0],$mes_ip_adrs[0]
        IF mes_sock_cnt>0 THEN
          .cnt = mes_sock_cnt-1
          IF .cnt>7 THEN
            .cnt = 7
          END
          FOR .i = 0 TO .cnt
            IF (mes_sock_ids[.i]==mes_sock_id) AND (mes_port_no[.i]==mes_port) THEN
              .found = TRUE
            END
          END
        END
        IF .found==FALSE THEN
          TYPE "MES通讯连接未就绪,等待重连,Socket_ID=",$ENCODE(mes_sock_id)
          mes_sock_id = -1
        ELSE
          mes_ack_miss = 0
          sock_connt = TRUE
          TYPE "机器人与MES服务器通讯连接成功!,Socket_ID=",$ENCODE(mes_sock_id)
        END
      END
    END
; 已连接：组帧、发送、接收回执
    IF sock_connt==TRUE THEN
      IF SWITCH(ERROR )<>0 THEN
        $robot_mode = "Error"
      ELSE
        IF (SWITCH(REPEAT )==-1) AND (SWITCH(CS )==-1) AND (SWITCH(POWER )==-1) THEN
          $robot_mode = "Run"
        ELSE
          $robot_mode = "T1"
        END
      END
      IF LEN($robot_programs)==0 THEN
        $robot_programs = "Main"
      END
      IF LEN($robot_process)==0 THEN
        $robot_process = "Panel_Welding_1"
      END
      IF work_a_state<>0 THEN
        .$a_state = "TRUE"
      ELSE
        .$a_state = "FALSE"
      END
      IF work_b_state<>0 THEN
        .$b_state = "TRUE"
      ELSE
        .$b_state = "FALSE"
      END
      IF work_c_state<>0 THEN
        .$c_state = "TRUE"
      ELSE
        .$c_state = "FALSE"
      END
      IF work_d_state<>0 THEN
        .$d_state = "TRUE"
      ELSE
        .$d_state = "FALSE"
      END
      work_weld_state = FALSE
      IF weld_sig_no<>0 THEN
        IF SIG(weld_sig_no) THEN
          work_weld_state = TRUE
        END
      END
      IF work_weld_state<>0 THEN
        .$w_state = "TRUE"
      ELSE
        .$w_state = "FALSE"
      END
; 六轴实时关节角 -> 定宽两位小数文本（逐字符去掉空格）
      HERE #mes_cur_jnt
      DECOMPOSE mes_jt[0] = #mes_cur_jnt
      .$raw = $ENCODE(/F9.2,mes_jt[0])+","+$ENCODE(/F9.2,mes_jt[1])
      .$raw = .$raw+","+$ENCODE(/F9.2,mes_jt[2])+","+$ENCODE(/F9.2,mes_jt[3])
      .$raw = .$raw+","+$ENCODE(/F9.2,mes_jt[4])+","+$ENCODE(/F9.2,mes_jt[5])
      .$joints = ""
      .ln = LEN(.$raw)
      FOR .k = 1 TO .ln
        .$ch = $MID(.$raw,.k,1)
        IF ASC(.$ch)<>32 THEN
          .$joints = .$joints+.$ch
        END
      END
; 帧分两段：字段 1~9 与六轴字段，TCP_SEND 按数组元素顺序一次发出
      $mes_tx_buf[0] = $mes_type+":"+$robot_type+","+$robot_mode+","+$robot_programs
      $mes_tx_buf[0] = $mes_tx_buf[0]+","+$robot_process+","+.$a_state+","+.$b_state
      $mes_tx_buf[0] = $mes_tx_buf[0]+","+.$c_state+","+.$d_state+","+.$w_state
      $mes_tx_buf[1] = ","+.$joints+";"
      $mes_send_data = $mes_tx_buf[0]+$mes_tx_buf[1]
      IF mes_debug<>0 THEN
        TYPE "MES发送:",$mes_tx_buf[0],$mes_tx_buf[1]
      END
      .buf_n = 2
      TCP_SEND mes_sret,mes_sock_id,$mes_tx_buf[0],.buf_n,mes_tout_send
      IF mes_sret<0 THEN
        TYPE "MES数据发送失败,错误代码=",$ENCODE(mes_sret)
        sock_connt = FALSE
      ELSE
        .max_length = 255
        .num = 0
        .ret = 0
        $mes_rx_buf[0] = ""
        TCP_RECV .ret,mes_sock_id,$mes_rx_buf[0],.num,mes_tout_recv,.max_length
        IF (.ret<0) OR (.num<1) THEN
          mes_ack_miss = mes_ack_miss+1
          IF mes_ack_miss>=mes_ack_max THEN
            TYPE "MES回执连续超时,判定链路断开,错误代码=",$ENCODE(.ret)
            sock_connt = FALSE
          END
        ELSE
          mes_ack_miss = 0
          IF LEN($mes_rx_buf[0])>0 THEN
            mes_ack_status = ASC($mes_rx_buf[0],1)
          ELSE
            mes_ack_status = 0
          END
        END
      END
    END
; 节拍：已连接按采集周期，未连接按重连周期
    IF sock_connt==TRUE THEN
      TWAIT mes_cycle_s
    ELSE
      TWAIT mes_reconn_s
    END
  END
.END
.PROGRAM mes_err_trap() #0;MES通讯异常自动处理（ONE陷阱，免人工复位）
; 陷阱内不得执行 TCP_*、运动命令或任何可能再次出错的指令（AS 手册 6.5）
  .err_no = ERROR
  IF .err_no<>0 THEN
    TYPE "MES通讯异常已自动处理,错误代码=",$ENCODE(.err_no)
  END
  mes_sock_id = -1
  sock_connt = FALSE
  mes_ack_miss = 0
  mes_ack_status = 0
  RETURNE
.END
.REALS
mes_ack_max = 5.0000
mes_ack_miss = 0.0000
mes_ack_status = 0.0000
mes_cycle_s = 0.0500
mes_debug = 0.0000
mes_err_cd[0] = 0.0000
mes_err_cd[1] = 0.0000
mes_err_cd[2] = 0.0000
mes_err_cd[3] = 0.0000
mes_err_cd[4] = 0.0000
mes_err_cd[5] = 0.0000
mes_err_cd[6] = 0.0000
mes_err_cd[7] = 0.0000
mes_ip[1] = 192.0000
mes_ip[2] = 168.0000
mes_ip[3] = 44.0000
mes_ip[4] = 1.0000
mes_jt[0] = 0.0000
mes_jt[1] = 0.0000
mes_jt[2] = 0.0000
mes_jt[3] = 0.0000
mes_jt[4] = 0.0000
mes_jt[5] = 0.0000
mes_port = 60000.0000
mes_port_no[0] = 60000.0000
mes_port_no[1] = 0.0000
mes_port_no[2] = 0.0000
mes_port_no[3] = 0.0000
mes_port_no[4] = 0.0000
mes_port_no[5] = 0.0000
mes_port_no[6] = 0.0000
mes_port_no[7] = 0.0000
mes_reconn_s = 2.0000
mes_sock_cnt = 0.0000
mes_sock_id = -1.0000
mes_sock_ids[0] = -1.0000
mes_sock_ids[1] = -1.0000
mes_sock_ids[2] = -1.0000
mes_sock_ids[3] = -1.0000
mes_sock_ids[4] = -1.0000
mes_sock_ids[5] = -1.0000
mes_sock_ids[6] = -1.0000
mes_sock_ids[7] = -1.0000
mes_sret = 0.0000
mes_sub_cd[0] = 0.0000
mes_sub_cd[1] = 0.0000
mes_sub_cd[2] = 0.0000
mes_sub_cd[3] = 0.0000
mes_sub_cd[4] = 0.0000
mes_sub_cd[5] = 0.0000
mes_sub_cd[6] = 0.0000
mes_sub_cd[7] = 0.0000
mes_tout_open = 5.0000
mes_tout_recv = 1.0000
mes_tout_send = 2.0000
sock_connt = 0.0000
weld_sig_no = 1.0000
work_a_state = 0.0000
work_b_state = 0.0000
work_c_state = 0.0000
work_d_state = 0.0000
work_weld_state = 0.0000
.END
.STRINGS
$mes_ip_adrs[0] = "192.168.44.1"
$mes_ip_adrs[1] = ""
$mes_ip_adrs[2] = ""
$mes_ip_adrs[3] = ""
$mes_ip_adrs[4] = ""
$mes_ip_adrs[5] = ""
$mes_ip_adrs[6] = ""
$mes_ip_adrs[7] = ""
$mes_rx_buf[0] = ""
$mes_send_data = "Mes_Info_Data:Kawasaki,T1,Main,Panel_Welding_1,FALSE,FALSE,FALSE,FALSE,FALSE"
$mes_tx_buf[0] = "Mes_Info_Data:Kawasaki,T1,Main,Panel_Welding_1,FALSE,FALSE,FALSE,FALSE,FALSE"
$mes_tx_buf[1] = ",0.00,0.00,0.00,0.00,0.00,0.00;"
$mes_type = "Mes_Info_Data"
$robot_mode = "T1"
$robot_process = "Panel_Welding_1"
$robot_programs = "Main"
$robot_type = "Kawasaki"
.END
