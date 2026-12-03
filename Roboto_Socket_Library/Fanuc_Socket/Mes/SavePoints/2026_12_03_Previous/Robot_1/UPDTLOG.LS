26/12/03 09:58:46

Version:  V9.40P/33/None
Build ID: V9.40197       7/8/2022

1A05B-2500-H510
1A05B-2500-H521
1A05B-2500-H539
1A05B-2500-H574
1A05B-2500-H763
1A05B-2500-H930
1A05B-2500-J684
1A05B-2500-R651
1A05B-2500-R726
1A05B-2500-R632
1A05B-2500-R648
1A05B-2500-R785
1A05B-2500-R796
1A05B-2500-R798
1A05B-2500-R801
1A05B-2500-R816
1A05B-2500-J536
1A05B-2500-J593
1A05B-2500-J644
1A05B-2500-J694
1A05B-2500-J742
1A05B-2500-R663
1A05B-2500-R806
1A05B-2500-R800
1A05B-2500-J591
1A05B-2500-J693
1A05B-2500-J880
1A05B-2500-R850
1A05B-2500-R843
1A05B-2500-J767
Z

 ***At the beginning of Auto Update.***

Img.Backup Yes     * must have one ' ' then 'yes' or 'no'
! Next what devices should be backed up:
! Each line needs the word "BackupDevice", then space then 
! the device name with ":"
BackupDevice FR:
BackupDevice FRA:
!BackupDevice RD:
!BackupDevice FR1:
! Next is whether saving the backup (all and image) after 
! auto update or not. Select 'YES' or 'NO' after 
! "AfterBackup" and one space. YES: save, NO: not save.
! When MC: does not have enough capacity, backup is not
! saved even if "AfterBackup YES".
AfterBackup NO
!
! Restore I/O status,  must have one ' ' then 'yes' or 'no'
SetUpIOstat Yes
MED:\00\TEMP\SYSPASS.SV file missing from backup

 ***At Cold Start.***

ERRALL.LS      Robot Name ROBOT 03-DEC-26 16:42:46  

1" 03-DEC-26 16:42:40 " SRVO-307 HBK close/HBK enabled (G:1)              " " WARN                          00000000"    "
2" 03-DEC-26 16:42:40 " R E S E T                                         " "                               00000000"    "
3" 03-DEC-26 16:42:38 " SYST-026 System normal power up                   " " WARN                          00000000"    "
4" 03-DEC-26 16:42:22 " VARS-207 NUMREG.VR loaded at startup              " " WARN                          00000000"    "
5" 03-DEC-26 16:42:16 " TPIF-218 MED:\00\TEMP\SENDSYSV.TP failed to load  " MEMO-006 Protection error occurred                " WARN                          00000000"    "
6" 03-DEC-26 16:42:16 " TPIF-218 MED:\00\TEMP\SENDEVNT.TP failed to load  " MEMO-006 Protection error occurred                " WARN                          00000000"    "
7" 03-DEC-26 16:42:16 " TPIF-218 MED:\00\TEMP\SENDDATA.TP failed to load  " MEMO-006 Protection error occurred                " WARN                          00000000"    "
8" 03-DEC-26 16:42:16 " TPIF-218 MED:\00\TEMP\REQMENU.TP failed to load   " MEMO-006 Protection error occurred                " WARN                          00000000"    "
9" 03-DEC-26 16:42:14 " TPIF-218 MED:\00\TEMP\GETDATA.TP failed to load   " MEMO-006 Protection error occurred                " WARN                          00000000"    "
10" 03-DEC-26 16:42:08 " VARS-206 NUMREG.VR will load at startup           " " WARN                          00000000"    "
11" 03-DEC-26 16:42:08 " VARS-004 $NUMREG memory not updated               " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
12" 03-DEC-26 16:42:02 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
13" 03-DEC-26 16:42:02 " FILE-063 (MED:\00\TEMP\SYSPASS.SV) is not loaded  " FILE-014 File not found                           " STOP.G                        00100110"    "
14" 03-DEC-26 16:42:02 " VARS-052 Variable $RCMCFG converted               " " WARN                          00000000"    "
15" 03-DEC-26 16:42:02 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
16" 03-DEC-26 16:42:02 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
17" 03-DEC-26 16:42:02 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
18" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
19" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
20" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
21" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
22" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
23" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
24" 03-DEC-26 16:42:00 " VARS-052 Variable $AWSPCR converted               " " WARN                          00000000"    "
25" 03-DEC-26 16:42:00 " VARS-052 Variable $AWSCFG converted               " " WARN                          00000000"    "
26" 03-DEC-26 16:42:00 " VARS-052 Variable $AWEPOR converted               " " WARN                          00000000"    "
27" 03-DEC-26 16:42:00 " VARS-052 Variable $AWEPCR converted               " " WARN                          00000000"    "
28" 03-DEC-26 16:42:00 " VARS-052 Variable $AWELOG converted               " " WARN                          00000000"    "
29" 03-DEC-26 16:42:00 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
30" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
31" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
32" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
33" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
34" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
35" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
36" 03-DEC-26 16:41:58 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
37" 03-DEC-26 16:41:56 " VARS-206 NUMREG.VR will load at startup           " " WARN                          00000000"    "
38" 03-DEC-26 16:41:56 " VARS-004 $NUMREG memory not updated               " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
39" 03-DEC-26 16:41:56 " SYST-040 Operation mode AUTO Selected             " " SERVO                         00110110"    "
40" 03-DEC-26 16:41:56 " VARS-052 Variable $TABUI_SCRN converted           " " WARN                          00000000"    "
41" 03-DEC-26 16:41:56 " VARS-052 Variable $TABUI_EDIT converted           " " WARN                          00000000"    "
42" 03-DEC-26 16:41:56 " VARS-052 Variable $TABUI_DCS converted            " " WARN                          00000000"    "
43" 03-DEC-26 16:41:56 " VARS-052 Variable $PSLGTEMP converted             " " WARN                          00000000"    "
44" 03-DEC-26 16:41:56 " VARS-052 Variable $PG_CFG converted               " " WARN                          00000000"    "
45" 03-DEC-26 16:41:54 " VARS-005 $PGTRACEDT PC array length ignored       " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
46" 03-DEC-26 16:41:54 " VARS-005 $PGTRACECTL PC array length ignored      " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
47" 03-DEC-26 16:41:54 " VARS-052 Variable $PARAM2_GRP converted           " " WARN                          00000000"    "
48" 03-DEC-26 16:41:54 " VARS-052 Variable $MRR2_GRP converted             " " WARN                          00000000"    "
49" 03-DEC-26 16:41:54 " VARS-052 Variable $IHMI_EDIT converted            " " WARN                          00000000"    "
50" 03-DEC-26 16:41:54 " VARS-005 $HSCD_GROUP PC array length ignored      " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
51" 03-DEC-26 16:41:54 " VARS-052 Variable $HOSTS_CFG converted            " " WARN                          00000000"    "
52" 03-DEC-26 16:41:54 " VARS-052 Variable $HOSTC_CFG converted            " " WARN                          00000000"    "
53" 03-DEC-26 16:41:54 " VARS-052 Variable $DIAG_GRP converted             " " WARN                          00000000"    "
54" 03-DEC-26 16:41:54 " VARS-052 Variable $DCS_SGN converted              " " WARN                          00000000"    "
55" 03-DEC-26 16:41:54 " VARS-005 $DB_RECORD PC array length ignored       " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
56" 03-DEC-26 16:41:54 " VARS-052 Variable $ALM_IF converted               " " WARN                          00000000"    "
57" 03-DEC-26 16:41:54 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
58" 03-DEC-26 16:41:54 " VARS-052 Variable $PSLGTEMP converted             " " WARN                          00000000"    "
59" 03-DEC-26 16:41:54 " VARS-052 Variable $PG_CFG converted               " " WARN                          00000000"    "
60" 03-DEC-26 16:41:52 " VARS-005 $PGTRACEDT PC array length ignored       " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
61" 03-DEC-26 16:41:52 " VARS-005 $PGTRACECTL PC array length ignored      " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
62" 03-DEC-26 16:41:52 " VARS-052 Variable $PARAM2_GRP converted           " " WARN                          00000000"    "
63" 03-DEC-26 16:41:52 " VARS-052 Variable $MRR2_GRP converted             " " WARN                          00000000"    "
64" 03-DEC-26 16:41:52 " VARS-052 Variable $IHMI_EDIT converted            " " WARN                          00000000"    "
65" 03-DEC-26 16:41:52 " VARS-005 $HSCD_GROUP PC array length ignored      " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
66" 03-DEC-26 16:41:52 " VARS-052 Variable $HOSTS_CFG converted            " " WARN                          00000000"    "
67" 03-DEC-26 16:41:52 " VARS-052 Variable $HOSTC_CFG converted            " " WARN                          00000000"    "
68" 03-DEC-26 16:41:52 " VARS-052 Variable $DIAG_GRP converted             " " WARN                          00000000"    "
69" 03-DEC-26 16:41:52 " VARS-052 Variable $DCS_SGN converted              " " WARN                          00000000"    "
70" 03-DEC-26 16:41:52 " VARS-005 $DB_RECORD PC array length ignored       " VARS-023 Array len creation mismatch              " WARN                          00000000"    "
71" 03-DEC-26 16:41:52 " VARS-052 Variable $ALM_IF converted               " " WARN                          00000000"    "
72" 03-DEC-26 16:41:52 " VARS-054 Sysvars - V9.40197       7/8/2022 loaded " " WARN                          00000000"    "
73" 03-DEC-26 16:41:30 " OPTN-017 No UPDATES on this media                 " " WARN                          00000000"    "
74" 03-DEC-26 16:41:28 " OPTN-018 No CUSTO additions on this media         " " WARN                          00000000"    "
75" 03-DEC-26 16:41:28 " OPTN-018 No Language additions on this media      " " WARN                          00000000"    "

 ***At Cold Start.***

F Number: YI73835
VERSION : LR ArcTool           
$VERSION: V9.40356       3/1/2024
DATE:     03-DEC-26 16:42 

MEMORY USAGE::

MEMORY DETAIL (MAIN):
Pools        TOTAL     AVAILABLE      LARGEST
TPP          512.0KB     475.5KB     475.5KB
PERM        3064.0KB    1563.1KB    1563.0KB
SYSTEM          .0KB       0.0KB       0.0KB
SHADOW      3349.2KB    1888.0KB      32.0KB
PAGE      378878.8KB  275089.2KB  275089.2KB
TEMP      150442.0KB  121209.3KB  113816.3KB
FROM      258095.0KB  193084.5KB

HARDWARE
FROM     256MB
DRAM    1000MB
SRAM       3MB

MEMORY DETAIL (MAIN - TASKS):
TASK        TOTAL     AVAILABLE     LARGEST   REALLOC
   1       62.8KB        38.9KB      37.0KB      0
   2       62.8KB        26.5KB      26.5KB      0
   3       62.8KB        26.7KB      26.7KB      0
   4       62.8KB        38.2KB      38.2KB      0
   5       62.8KB        40.7KB      40.7KB      0
   6       62.8KB        40.7KB      40.7KB      0
   7       62.8KB        40.7KB      40.7KB      0
   8       62.8KB        40.7KB      40.7KB      0
   9       62.8KB        40.7KB      40.7KB      0
  10       62.8KB        40.7KB      40.7KB      0
  11       62.8KB        40.7KB      40.7KB      0
  12       62.8KB        40.7KB      40.7KB      0
  13       62.8KB        40.7KB      40.7KB      0
  14       62.8KB        40.7KB      40.7KB      0
  15       62.8KB        40.7KB      40.7KB      0
  16       62.8KB        40.7KB      40.7KB      0
  17       62.8KB        32.8KB      32.8KB      0
  33       62.8KB        61.6KB      61.6KB      0
  34       62.8KB        29.0KB      29.0KB      0
  35     2398.8KB      1513.0KB    1430.9KB      0
  36     1518.8KB       917.8KB     916.0KB      0
  37      126.8KB       125.9KB      64.0KB      1
  38     5585.5KB       121.2KB      64.0KB     56
  39     4238.5KB      4166.0KB     345.1KB     12
  40       62.8KB        61.9KB      61.9KB      0
  41      134.8KB        42.4KB      35.5KB      1
  42      190.8KB        90.3KB      31.0KB      2
  47       62.8KB        61.9KB      61.9KB      0
  51       62.8KB        58.4KB      58.4KB      0
  52     7998.8KB      7157.3KB    5705.8KB      0
  54       62.8KB        49.6KB      49.6KB      0
  55       62.8KB        54.5KB      54.4KB      0
  63       62.8KB        48.8KB      48.8KB      0
  71       62.8KB        61.7KB      59.8KB      0
  72       62.8KB        61.9KB      61.9KB      0
  73      222.8KB        64.6KB      30.4KB      2
  74       62.8KB        61.7KB      61.7KB      0
  75       62.8KB        61.9KB      61.9KB      0
  76      126.8KB        63.4KB      63.3KB      1
  77       62.8KB        27.6KB      27.6KB      0
  78      254.8KB       201.1KB     201.1KB      0
  79       62.8KB        61.8KB      61.8KB      0
  80       62.8KB        59.6KB      59.6KB      0
  97       62.8KB        58.5KB      58.5KB      0
  99       62.8KB        61.1KB      61.1KB      0
 100       62.8KB        60.2KB      60.1KB      0
 101       62.8KB        50.8KB      50.8KB      0
 102       94.8KB        93.9KB      93.9KB      0
 103       94.8KB        93.9KB      93.9KB      0
 104       94.8KB        93.9KB      93.9KB      0
 105       94.8KB        93.9KB      93.9KB      0
 106       94.8KB        93.9KB      93.9KB      0
 107       94.8KB        93.9KB      93.9KB      0
 108       94.8KB        19.7KB      19.7KB      0
 109      958.8KB       860.3KB     860.3KB      0
 111       62.8KB        61.9KB      61.9KB      0
 112     6158.8KB      3578.3KB    3578.3KB      0
 113       62.8KB        61.9KB      61.9KB      0
 114       62.8KB        61.9KB      61.9KB      0
 115       62.8KB        61.8KB      61.8KB      0
 119      254.8KB       229.8KB     229.8KB      0
 125       62.8KB        61.9KB      61.9KB      0
 132       62.8KB        61.4KB      61.4KB      0
 136       62.8KB        52.4KB      52.4KB      0
 137       62.8KB        61.9KB      61.9KB      0
 147       62.8KB        61.9KB      61.9KB      0
 149       62.8KB        58.1KB      58.0KB      0
 150       62.8KB        51.9KB      51.9KB      0
 153       62.8KB        60.6KB      60.6KB      0
 159     4094.8KB      3128.0KB    3127.6KB      0
 166       62.8KB        28.9KB      28.9KB      0
 170      190.8KB       105.0KB      64.0KB      2
 171       62.8KB        56.7KB      56.7KB      0
 174       62.8KB        61.2KB      61.2KB      0
 177       62.8KB        60.9KB      54.9KB      0
 182       62.8KB        51.4KB      51.4KB      0
 184       62.8KB        61.5KB      61.5KB      0
 186       62.8KB        51.9KB      51.9KB      0
 187      254.8KB       105.3KB      31.0KB      3
 188       62.8KB        62.8KB      62.8KB      0
 189       62.8KB        62.8KB      62.8KB      0
 190       62.8KB        62.8KB      62.8KB      0
 191       62.8KB        62.8KB      62.8KB      0
 192       62.8KB        61.9KB      61.9KB      0
 193       62.8KB        62.8KB      62.8KB      0
 194       62.8KB        61.8KB      61.8KB      0
 195      286.8KB        53.0KB      47.0KB      3
 198       62.8KB        61.8KB      61.8KB      0
 199       62.8KB        62.8KB      62.8KB      0
 207       62.8KB        61.9KB      61.9KB      0
 209       62.8KB        61.9KB      61.9KB      0
 211       62.8KB        58.7KB      58.7KB      0
 214       62.8KB        61.9KB      61.9KB      0
 217       62.8KB        12.1KB      12.1KB      0
 221       62.8KB        54.1KB      54.1KB      0
 231       62.8KB        28.1KB      28.1KB      0
 232       62.8KB        61.8KB      61.8KB      0
 234       62.8KB        51.9KB      51.9KB      0
 239       62.8KB        61.4KB      61.4KB      0
 240       62.8KB        52.9KB      52.9KB      0
 241     1534.8KB        56.9KB      49.8KB      1
 256       62.8KB        62.8KB      62.8KB      0
 257       62.8KB        62.8KB      62.8KB      0
 258       62.8KB        62.8KB      62.8KB      0
 259       62.8KB        62.8KB      62.8KB      0
 260       62.8KB        62.8KB      62.8KB      0
 261       62.8KB        62.8KB      62.8KB      0
 262       62.8KB        62.8KB      62.8KB      0
 263       62.8KB        62.8KB      62.8KB      0
 264       62.8KB        62.8KB      62.8KB      0
 265       62.8KB        62.8KB      62.8KB      0
 297      142.8KB        67.7KB      61.1KB      1
 298       62.8KB        61.4KB      61.4KB      0
 300       62.8KB        43.0KB      42.9KB      0
 301       62.8KB        61.9KB      61.9KB      0
 302       62.8KB        61.9KB      61.9KB      0
 305       62.8KB        61.9KB      61.9KB      0
 313       62.8KB        57.8KB      57.8KB      0
 317       62.8KB        61.9KB      61.9KB      0
 322     9618.8KB      9569.5KB    9562.5KB      0
 323       62.8KB        61.9KB      61.9KB      0
 330       62.8KB        61.9KB      61.9KB      0
 332       62.8KB        59.6KB      59.6KB      0
 337      502.8KB        60.8KB      55.9KB      3
 341       62.8KB        61.9KB      61.9KB      0

860 memconfig skipped for virtual.

TEACH PENDANT:
Total -    0.0KB   Current -   0.0KB    Minimum -    0.0KB** Update Complete 03-DEC-26 16:42 

26/12/03 19:44:44

Version:  V9.40P/57/None
Build ID: V9.40356       3/1/2024

1A05B-2500-H574
1A05B-2500-H538
1A05B-2500-R806
1A05B-2500-J880
1A05B-2500-R796
1A05B-2500-J684
1A05B-2500-R663
1A05B-2500-J742
1A05B-2500-R798
1A05B-2500-R785
1A05B-2500-R651
1A05B-2500-R632
1A05B-2500-R816
1A05B-2500-J593
1A05B-2500-R800
1A05B-2500-J591
1A05B-2500-R641
1A05B-2500-R850
1A05B-2500-J693
1A05B-2500-R843
1A05B-2500-R801
1A05B-2500-J644
1A05B-2500-J694
1A05B-2500-J536
1A05B-2500-R648
1A05B-2500-R726
1A05B-2500-J767
1A05B-2500-FVRC
1A05B-2500-H763
Z
