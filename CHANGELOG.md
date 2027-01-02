# 更新日志

本文件同时是 GitHub Release 的更新说明来源：发布 `v*` 标签时，工作流会取对应章节作为 Release 正文。

## [未发布]

### 修复：修改解锁时间左栏再次显示 CUSA28183_00-00 空记录
- 原因：`trophy_local.db` 里被奖杯服务重新写入了一条 `status=1` 的墓碑记录
  （`trophy_title_id='CUSA28183_00-00'`，`title`/`trophy_num` 均为 NULL，无明细、无 conf/data 文件）。
  PS4 官方奖杯界面只显示 `status=0` 的正常标题，不会显示这种墓碑；工具的列表查询此前未过滤 `status`。
- 修复：`TrophyEditor.LoadGames()` 的查询改为 `FROM tbl_trophy_title WHERE status=0`，
  以后即使系统再补回这类空壳墓碑，也不会出现在列表里。

## [v1.0.13] - 2027-01-02

### 新功能：发送到 PS4 安装（移植自 Loopayeh/pkg-sender）
- 主界面新增勾选框「打包后发送到 PS4 安装」（本次生成的包依次全发）与按钮「发送到 PS4」。
- 「发送到 PS4」发送右侧「输出文件」列表里选中的 **1 个或多个 PKG**（Ctrl/Shift 多选），
  逐个发送并汇总结果；未选中时提示先选中；同一路径重复生成自动去重。
- 新增 `src/Ps4Sender.cs`：电脑端 TCP HTTP 文件服务（默认 9898，被占则顺延），
  `/pkg`（完整文件 + Range）、`/pkg/pkg.pN`（BGFT 分片切片）、`/json/pkg.json`（GoldHEN 清单：
  originalFileSize / packageDigest（PKG 0xFE0 起 32B）/ pieces），发送完成后保持服务供主机异步下载。
- 主机模式自动识别：RPI（`GET :12800/api` 含 "Unsupported method"）→ `POST :12800/api/install`
  `{"type":"direct","packages":["http://电脑:9898/pkg"]}`；否则 GoldHEN（`:9090/status` ready，或
  9090/9021/9020 可连）→ 向 binloader 注入内嵌 `native/ps4_dpi_payload.bin`（把电脑 IP + 回连端口
  打进 0xB4 标记处，失败可重试），等主机 15s 回连后写安装信息（清单 URL / 标题 / CONTENT_ID /
  PS4+CATEGORY / 大小 / 图标）。
- 电脑 IP 自动选与 PS4 同 /24 的网卡；`.csproj` 增加 `native/ps4_dpi_payload.bin` 内嵌资源。
- 修复：发给主机的 CONTENT_ID 改用**生成包自己的**（读 PKG 头 0x40 起的 36B，
  `EP3678-XDPXxxxxx_00-ADPOFE0000000001`）。之前用原游戏的 CONTENT_ID，原游戏已安装时
  BGFT 按 CONTENT_ID 第二段认应用，返回 `SCE_BGFT_ERROR_SAME_APPLICATION_ALREADY_INSTALLED`
  （klog: `[BGFT] ERROR: [2289]`），界面表现为发送失败。
  注意：同一 TITLE_ID 已装在主机上时再发仍会 2289，需先卸载旧包。

### 修复：单组游戏 npbind 服务标签非 0 时打出的包启动报 NP-34940-0（0x805516F7）
- 现象：热血物语SP（NPWR37739，XDPX54520）/ 热血三国志 乱世风云（NPWR42899，XDPX46416）
  两个包装上后启动报 `NP-34940-0`（无法启动应用程序），解锁器日志里没有任何运行记录。
- 原因：这两个游戏的 `npbind.dat` 只有一块但 NP Service Label 是 `'1'`（不是常见的 `'0'`）。
  包内 `sce_sys/trophy/trophyNN.trp` 的编号 NN 必须等于这个服务标签；PkgBuilder 以前一律写
  `trophy00.trp`（gp4 里也写死），系统启动时的 promote 校验返回 `0x805516f7`
  `SCE_NP_TROPHY_ERROR_SERVICE_LABEL_NOT_MATCH`，直接拦住启动。
- 修复（PkgBuilder）：新增 `SingleServiceLabel(npbind)`（单块 npbind 读块 +0x10 的 ASCII 数字
  作服务标签）；单组打包 TRP 时写 `sce_sys/trophy/trophyNN.trp`（NN=00/01/…）并删掉模板占位
  `trophy00.trp`，gp4 里写死的 `trophy00.trp` 条目同步改名；不打包 TRP 的分支不变。
  解锁器读取的 `games.csv` 本来就按同一字节生成 label，无需改动。

### 新功能：打包源头检测「奖杯无法注册」风险并提醒
- 导入 PKG、本地分块/压缩包提取、网盘直取、FTP 补齐与打包前统一做自检（`TrophyCheck.cs`）：
  - 源包无有效 trophyNN.trp，或 TRP 含 DLC 奖杯组（GRxxx.PNG）→ 走无 TRP 模式，需主机已有定义；
  - 合集/多奖杯集（npbind 多个 NPCOMMID）→ 不打包 TRP，需主机上每个作品都启动过；
  - npbind 被清空 / 异常（解析不出 NPCOMMID、service label 非数字、块数异常或 label 重复）→
    解锁器会注册出 `CUSAxxxxx_00` 这类非法奖杯集、无法注册奖杯；
  - 源包含多个 trophyNN.trp 但只打包编号最小的一个。
- 主列表「状态」列直接显示「可打包 ⚠ …」或「npbind被清空，需原版」并用橙色标记，鼠标悬停看完整原因；
  导入完成后弹出汇总，高级模式提取日志与打包日志也输出 `⚠ 奖杯注册提醒`。
- npbind 被清空的包只做风险提醒：签名（NpCommunicationSignature）是 Sony 私钥签名、再用该游戏
  nptitle 密钥加密，自己改编号/重算 SHA-1 只能过「能解密」、过不了主机验签
  （实测 `0x80551685 INVALID_NPCOMMSIGN` → `0x80551686 NPCOMMSIGN_VERIFICATION_FAILURE`），
  所以工具不生成、不改写 npbind，提示换该游戏原版（未清空 npbind 的）安装包重新导入即可。
- FTP 源额外用 SIZE 检查主机 `/user/trophy/conf/<NPWR>/TROPHY.TRP` 是否齐全（不下载文件本体），
  对合集直接指出主机上还没启动过、缺少定义的作品。

### 修复：多 DLC 组 + 主机缺定义 → 上传 TRP 到主机生成奖杯定义（修复 0x80551626 / NP-32062-3）
- 多组游戏仍不打包 trophy00.trp（NP-32062-3 教训）：改为把 TRP 直接上传到主机
  `/user/trophy/conf/<NPWR>/`（TROPHY.TRP + 自动生成的 TRPPARAM.INI）生成定义，
  解锁器随后即可注册，无需先启动游戏。
- 主列表打包前（含本地/网盘/FTP 来源）检查主机 conf；单奖杯集且缺定义时弹窗确认自动上传并复查；
  高级模式直接出包也静默执行同一逻辑（日志写明）。`force-trophy-trp` / `no-trophy-trp` 标记保留。

### 变更：解锁器（0 号白金杯不排进解锁计划；完成后重读奖杯状态）
- 0 号奖杯等级为 1（白金）时，一键解锁计划里不再包含它——顺序表里写了 `0` 也跳过，
  无顺序表时也不追加到末尾；其它奖杯全解锁后由系统自动补发白金。
- 手动按 X 解 0 号白金只提示「0 号是白金杯：其它奖杯全解锁后自动获得，不用手动解」，
  不发起解锁调用（省掉每次必报的 `0x8055160d`）；返回 0x8055160d 的提示文案同步。
- 自动解锁全部跑完（或 L1+○ 停止）后立即重读一次奖杯状态（`api_refresh` 逐杯重读 IsUnlocked），
  完成面板显示「白金杯：已解锁（绿）/ 未解锁（黄，可能还有其它奖杯未解）」，日志写
  `refresh after auto: platinum unlocked=0/1`。
- PkgStudio 顺序表模板注释同步：0 号是白金时不用写，写了也会被忽略。

### 变更：「修改解锁时间」左侧列表：进度 → 最后奖杯解锁时间，支持点表头排序
- 左栏列改为 游戏 / **最后解锁时间** / 编号；时间取 `tbl_trophy_title.time_last_unlocked`
  （转本地时间显示 `yyyy-MM-dd HH:mm`，没有则 `—`），搜索也匹配这一列；左栏默认宽 380→440。
- 点列标题排序：游戏名 / 最后解锁时间 / 编号，再点同一列切换升序/降序。

### 变更：去掉「快速模式（Trophy Unlocker Pro 方式）」
- 去掉主界面 `chkFast`、`AppSettings.FastMode`、`PkgBuilder` 的 fastMode（eboot_fast.bin /
  tu_list.txt / tu_slot.txt）、`AdvancedForm` 的 fastMode 参数、workflow 里拷 eboot_auto.bin 的步骤，
  删除 `native/eboot_auto.bin`。现在只保留自研 UI eboot。

### 修复：本地压缩分块读取单个 .pkg 时同一分卷内随机读未重新定位
- `ConcatStream.OpenFor` 在偏移仍落在当前已打开分卷时直接 return，没把文件指针移到新偏移，
  单文件 `.pkg`（或同一分卷内多次读取）会读到上一个偏移之后的数据，导致加密条目解密错乱、
  解出的 npbind/trophy 被误判为异常。现在每次随机读都会正确 seek 到目标偏移。

### 修复：表格里直接粘贴整段 cURL 时 Cookie 丢失
- 表格内直接 Ctrl+V 走与「粘贴」按钮相同的解析；整段 cURL 留在单元格里时点「开始提取」也会
  自动重新拆出 URL / Cookie / 密码（手工填写的 Cookie / 密码优先保留），一格里多行 cURL 自动展开。
- 状态栏显示「已粘贴 N 条新链接（其中 M 条已识别 Cookie）」；实测夸克首卷直链 + Cookie 回归通过。

## [v1.0.12] - 2026-12-31

### 网盘直取：夸克 Cookie 识别 + RAR/ZIP 分卷直链 + 同系列只取首卷
- 修复浏览器「复制为 cURL」（bash 多行 `\` 续行 / cmd `^` 续行）粘贴后只留下 URL、
  Cookie 整段丢失的问题：现在先拼成一行再拆 URL / Cookie / 密码。
- Cookie 提取新增 `-H 'Cookie: ...'` / `--header`，并自动还原 cmd 的 `^&` `^=` 等转义；
  `-b` / `--cookie` 保持原样。
- 412 Precondition Failed 给出明确原因与处理办法：夸克直链必须带 Cookie，带了还 412 多半是直链过期。
- 网盘直取新增 RAR / ZIP 分卷直链（`.part01.rar` / `.part1.rar` / `.rar+.r00` / `.zip` / `.zip.001`）：
  按「下载量(MIB)」只下开头 N MB，用内置 `UnRAR.exe` / Deflate 流式解出包内 PKG 的条目表与命中条目，
  数据不够自动翻倍重试（上限 2 GB），不下载整个游戏、不落地完整 PKG。
- **同系列分卷只处理首卷**：整段 cURL 列表常把 part01..part15 全粘进来，现在按文件名识别同系列分卷，
  只处理编号最小的一卷（part01 / .001），其余行标记「跳过」且不发任何请求；
  单独贴非首卷直链也会立即提示「这是第 N 卷，只需要首卷」，下载 0 字节。
- 实测（夸克网盘直链 + Cookie，`CUSA16570 v1.61.part01.rar`，包内 58.77 GB《Cyberpunk 2077》）：
  只下载 101 MB / 9.2 s 就解出 14.9 MB 前缀，读出 `param=2316 / nptitle=160 / npbind=532 /
  trophy=2,730,240`（1 个 TRP）；贴入 part01 + part02 两行时 part01 正常处理、part02 直接跳过；
  单独贴 part02 直链 19 ms 报错、下载 0 字节。

## [v1.0.11] - 2026-12-31

### 高级模式：移植网盘批量提取 + 本地压缩分块按需读取
- 顶栏新增「高级模式」窗口，移植 Trophy Unlocker Pro 的「网盘批量提取」页签：
  表格化逐行直链 / 整段 cURL（自动拆 URL、`-b` Cookie、行末 `|密码`），支持粘贴、导入 txt、
  URL 去重、全局密码、下载量、状态实时回写、取消。
- `.pkg` 直链按 Range 只读开头 1MB 解析条目表，再只下载命中的 `PARAM_SFO / NPTITLE_DAT / NPBIND_DAT /
  trophyNN / ICON0_PNG` 与 key3 解密所需的 `ENTRY_KEYS`，不下载整包即可出解锁包；
  复用 `PkgNeeded.FillFrom` 的 key3 解密与 `PkgBuilder` 生成流程。
- 新增「本地压缩分块提取」：选中或拖入分卷首卷自动找齐同系列分卷
  （`.7z.001` / `.zip.001` / `.z01` / `.part1.rar` / `.r00` / `.pkg.001` / `.part1` 等）。
  分块 PKG 用 `ConcatStream` 虚拟拼接随机读；压缩分卷用内置 `native/7za.exe`、`native/UnRAR.exe`
  列目录后流式输出，只消费「头部 + 条目表 + 命中条目」并立刻终止解压，不整体解压、不落地完整 PKG。
- 诊断入口：`--probe-local <分块包首卷> <结果文件> [密码]`、`--probe-remote <直链> <结果文件> [Cookie]`。
- 修复 RAR 分卷中文目录乱码与大小解析：`UnRAR` 输出按本地 ANSI 代码页解码，并改用 `l -v` 读取真实文件大小。
- 实测（26 MB 合集包 XDPX52873，24.5 MiB / 26,345,472 B）：
  分块 PKG（26 块）消费 1.0 MB / 48 ms；7z 流式消费 3.5 MB / 196 ms；zip 流式消费 3.5 MB / 162 ms；
  带密码 7z 消费 3.5 MB / 182 ms；本地 Range HTTP 服务模拟网盘直取下载 1.0 MB / 70 ms。
  五种方式读出的 param/nptitle/npbind 与直接读原 PKG 完全一致。
- 真实 RAR 分卷实测（3.00 GB 首卷内 34.33 GB 的《It Takes Two》CUSA16742）：
  仅消费 19.1 MB / 13.3 s，读出 `param=2008 / nptitle=160 / npbind=532 / trophy=1,795,840`（1 个 TRP），
  未整体解压、未落地完整 PKG。

## [v1.0.10] - 2026-12-26

### 修复与界面
- **FTP 打包缺少奖杯文件不再静默成功**：`EnsureFiles` 只在确实拿到有效 `TROPHY.TRP`（magic `DCA24D00`）后才算补齐；
  缺件时会标记左侧状态为「缺少奖杯文件（不可打包）」，并给出明确原因拒绝生成 PKG，避免打出的残缺包装回主机报错。
  同时会遍历 npbind / nptitle 中的全部 NPWR 编号查找 conf 目录，兼容合集类游戏；`PkgBuilder` 也加了 FTP 源硬校验兜底。
- psnine 导入时间轴对话框新增「跳转连接」按钮：按当前选中 NPWR 数字编号打开 `https://www.psnine.com/psngame/{编号}`，
  若输入框已带 `?psnid=` 会一并带上。

## [v1.0.9] - 2026-12-25

### 界面与生成 PKG 改进

- **记住连接设置**：上次输入的 PS4 IP、FTP 端口、快速模式开关与「写入前备份」开关保存到 `%LOCALAPPDATA%\PkgStudio\settings.ini`；
  主界面与「修改解锁时间」窗口都增加「端口」输入框（默认 2121），扫描、读取、写入、还原全链路都按所填端口连接。
- **「修改解锁时间」左侧列表对齐参考工具**：改为「游戏 / 进度 / 编号」三列，不再把进度和 NPWR 挤在名称后面；
  窗口整体可缩放，左侧栏和中间奖杯表都能拖动分隔条调整宽度。
- **列表搜索**：主 UI 游戏列表与「修改解锁时间」左侧列表都支持按游戏名称、CUSA / Title ID、NPWR 过滤
  （修改时间窗口若已导入过对应游戏，还可按 CUSA 搜到相应奖杯集）。
- **去掉一键解锁默认 1 秒间隔**：自研 eboot 无顺序表时的默认解锁间隔改为 0 秒，一键解锁不再逐个等待。
- **生成 PKG 新增「快速模式」**：勾选后使用 Trophy Unlocker Pro 的自动解锁 eboot（`eboot_auto.bin`，进包即全自动解锁，
  写入 `tu_list.txt=all` / `tu_slot.txt`），**图标仍保留现有「游戏封面 + 奖杯」合成方式**；
  常规模式（自研 UI + 顺序表）保持原样。
- 挂载报错 `0x80020060` 增加明确提示（游戏仍在运行占用 `trophy.img`，退出游戏回 XMB 后重试）。
- 修复打开「修改解锁时间」时 `SplitterDistance` 越界报错：分隔条最小宽与初始位置改为窗口加载后按实际宽度设置。
- **修复奖杯界面 `NP-35645-3` 报错**：写入 DB 时不再清空 `tbl_trophy_flag` / `tbl_trophy_title` 的 `revision`。
  实测空 `revision` 会让 ShellUI 报 `NP-35645-3` 且不会自行修复；保留原 40 位 `revision` 时奖杯界面正常。
  若此前已被旧版工具清空，可从 `/data/trophy_bak/` 里对应套写入前的备份补回原 `revision`（只补该字段、保留已改时间）。

### 「连接解锁」改为「修改解锁时间」（只改已解锁的时间，不再直接改 DB 解锁）

- **纠正 v1.0.8 的方向性错误**：只改 `trophy_local.db` 的 `unlocked` 字段不会写进加密的 `trophy.img`（里面的 `TRPTITLE/TRPTRANS`），
  属于假解锁——进游戏或同步 PSN 会按 img/服务器状态还原。解锁请先用 PKG 跳杯工具在 PS4 上正常解锁。
- 主界面按钮与窗口改为「修改解锁时间」：只针对**已解锁**的奖杯改时间，永不改 `unlocked`、进度、`sync_req_num` / `sync_pending_num`。
- **真正的三份同改**（参考 Trophy Unlocker Pro 的 `TrpWriter` / `TrpDat`，已在本机 14.05 固件实测挂载/读取/卸载通过）：
  - 自动复用或经 GoldHEN BinLoader(9090) 注入内置 `tu_payload.elf`（内嵌在 exe 资源里），`TMOUNT` 挂载 `trophy.img`，
    改写里面的 `TRPTITLE.DAT`（0x800 每杯时间 + 0x600/0x700 最后解锁时间）与 `TRPTRANS.DAT`（0x200 同步记录时间对）。
  - 写回走 SHA256 回读校验，`TUMOUNT` 确认 `ret=0` 后再改 `trophy_local.db`（`time_unlocked` / `time_unlocked_uc`，
    标题行 `time_last_unlocked`；不动 `revision`）。
  - 只把「img 内确实已解锁且改成功」的杯同步进 DB，杜绝 img/DB 不一致。改完进游戏、重启都不会再被打回。
- **保留 CSV 导入**：`ID,YYYY-MM-DD HH:mm:ss`（表头跳过），现在只改已解锁行的时间，未解锁行明确计数跳过。
- **新增 psnine（psnine.com）时间轴导入 + 整体偏移**：
  - 粘贴带 `?psnid=` 的奖杯页网址，先校验 `/psngame/` 编号与当前 NPWR 一致；只取网页「已获得」且本地已解锁的杯。
  - 两轮匹配（先名称、再页面 `#编号 = trophyid + 1` 且等级一致），同分钟按 trophyid 分配秒数、白金排最后防倒挂。
  - 偏移功能：可选「向后推迟（+）」或「向前提前（-）」，自定义天/时/分/秒，对话框实时显示偏移总量；
    结果限制在 2013-11-15 ~ 当前时刻内。
- 去掉已不适用于「只改时间」的「已解锁不覆盖时间」开关；改为「允许修改白金杯的时间」（默认开启）。手动应用支持多选。
- **备份与还原（可选，默认关闭）**：「修改解锁时间」窗口新增「写入前备份」勾选框，默认不开启、不写任何备份；
  勾选后 DB 原件备份到 `/data/trophy_bak/`，`TRPTITLE.DAT` / `TRPTRANS.DAT` / `trophy_local.db` 三份原件同时备份到电脑
  `%LOCALAPPDATA%\PkgStudio\trophy_time_backup\<NPWR>_<时间>\`，并可用「从备份还原这套奖杯」按钮一键写回。

- 边界提示写进界面：PSN 服务端只增不改，已同步到 PSN 的杯线上时间不会被覆盖；未同步的杯在之后同步 PSN 时按新时间上传。

## [v1.0.8] - 2026-11-26

本次主打**连接解锁**：主界面蓝色按钮，直连 PS4 的 GoldHEN FTP（端口 2121），
直接给奖杯写自定义解锁时间戳——不需要打包 PKG、不需要调主机时钟、不需要碰加密的 `trophy.img`。

### 连接解锁
- 界面改成三栏：左栏列出 FTP 扫到的全部奖杯集（名称 + 进度），中间是奖杯明细，右侧是时间编辑。
- 手动填本机日期时间（写入自动转 UTC），或导入 CSV（`ID,YYYY-MM-DD HH:mm:ss`，表头自动跳过）。
- 新增「已解锁不覆盖时间」开关，**默认开启**：主机上已经解锁的奖杯保留原有时间，不被覆盖。
  单杯应用、CSV 导入、写入三处都遵守，判断依据是写入那一刻主机的真实状态；
  原本已解锁的行用浅蓝底色标出。要给这些杯改时间，取消勾选即可。
- 白金杯默认跳过（全收集后系统自动授予），勾选后可强制写入。

### 安全边界
- 只改 `tbl_trophy_flag` 的 `unlocked` / 两个时间字段 + `tbl_trophy_title` 的进度统计，
  **绝不动 revision / 游戏名 / 身份摘要**（实测改了会被服务判定不符、整体重建为 0）。
- 写入前自动备份到主机 `/data/trophy_bak/trophy_local_<NPWR>_<时间>.db`，
  不再往奖杯库目录里堆 `.bak` 文件，日后一次性删掉整个目录即可回滚。
- 写入前检查 `data/<NPWR>/trophy.img` 是否存在，对没初始化过奖杯数据的游戏直接拒绝写入。
- 全局异常兜底：未处理异常写进 `%TEMP%\pkgstudio-crash.log` 并弹窗，不再静默闪退。

### ⚠ 写完必须完整重启
写完 db 后**完整重启 PS4（关机再开，不要待机）**，重启前**不要启动这个游戏、也不要先开奖杯应用**。
游戏启动会按 `trophy.img` 的旧状态重建奖杯数据，把刚写的解锁一并清回 0。
实测：写完进游戏找奖杯，67 秒内进度被清回 0%；同样一份写入 + 完整重启则稳定保持 100%。

### 修复
- 修复 v1.0.7 点击「连接并读取」闪退：SQLite 打开改用直接 Windows 路径
  （原先 `file:C:/...` 缺 `///`，被当成相对路径打不开，异常在 UI 回调里未捕获直接崩进程），
  并给该回调加 try-catch。

### 按需读取大包（PKG 导入）
- 导入 PKG 改为**只解析头部/条目表 + 读取所需的小条目**（param.sfo / nptitle / npbind / icon0 / trophyNN），
  不再让上游 `Read_PKG` 为所有条目 `new byte[size]`——几十 GB 的游戏本体不再进内存，
  也避开了 32 位条目 offset 导致靠后条目读不到的问题。
- 加密条目沿用原版 key3 解密（RSA key seed + AES-CBC），只对目标条目做；
  不支持的加密类型/异常包才退回原版全量读取。
- 新增诊断入口：`PkgStudio.exe --probe <pkg路径> <结果文件>`，不启动界面，跑一遍读取并把结果写出，便于验证大包。
- 实测 CUSA34390（GoW Ragnarök，96,191,381,504 字节 / 约 89.6 GiB）：按需读取 81 ms，
  完整拿到 param 6336B、nptitle 160B、npbind 532B、trophy 3.7MB，无回退、无整包解压。

### 奖杯文件不再限定 trophy00
导入 PKG 时不再要求奖杯文件必须叫 `trophy00.trp`：实测《PROTOTYPE BIOHAZARD》(CUSA06545)
只有 `trophy01.trp` / `trophy02.trp`，鬼泣合集、Uncharted Legacy 等也带多个 TRP，旧版只认
`trophy00` 会把这类包判成缺件、丢掉已读到的 param/nptitle/npbind 转去走 orbis 解包而失败。
现在按 `TROPHY__TROPHY<编号>_TRP` 前缀匹配任意编号、收集全部 TRP，主 TRP 取编号最小的；
`trophy*.trp` 在解包路径里也改成通配。TRP 变为可选：包里没有 TRP 时自动走 no-trophy-trp
（靠主机 `/user/trophy/conf/` 已有定义注册），和合集包的处理一致。

## [v1.0.6] - 2026-11-21

奖杯列表右侧新增**奖杯种类**显示：白金 / 金 / 银 / 铜，按等级用不同颜色。
等级来自 `OrbisNpTrophyDetails.Unk00`（OpenOrbis 头文件里没有命名字段，数值与奖杯库
`tbl_trophy_flag.grade` 一致：1 白金、2 金、3 银、4 铜）；启动时把头 8 个奖杯的
`Unk00 / Unk01` 原始值写进 `/data/trophy_unlocker.log`，方便核对字段位置。

另外放宽 0 号奖杯的限制：**只有确认它是白金（等级 = 1）时才禁止单独解锁、并在一键解锁里
排到最后**；没有白金的游戏、以及**等级读取不到**（多为隐藏奖杯，解锁前不暴露等级，而隐藏
奖杯不可能是白金）的情况，一律按普通奖杯处理 —— 可以直接按 X 解锁，也会按正常顺序进入
一键解锁计划。若系统仍拒绝白金解锁（0x8055160d），会给出明确提示。

## [v1.0.5] - 2026-11-20

解锁器界面在奖杯名称下方增加**奖杯说明**：数据取自 `sceNpTrophyGetTrophyInfo` 的
`TrophyDetails`，换行压成空格，按 UTF-8 字符边界截断并在一行内显示。
已解锁的名称为白色、说明为绿色（亮色）；未解锁的名称和说明都是暗灰色，一眼能分清。
行高由 56 增到 68，一页从 14 条调整为 11 条，保证底部状态栏不被盖住。

## [v1.0.4] - 2026-11-16

界面和出包细节的一轮收拾：包名不再丢中文、图标能从主机上取到、输出目录默认跟着 exe 走。

### 新增

- **包名保留非英文字符**：以前文件名词白名单只留 `A-Z 0-9 空格 - _`，中文标题全被吞掉，出来的包只剩 `_XDPXxxxx.pkg`。现在只替换 Windows 不允许的 `\ / : * ? " < > |`（换成对应全角字符），中文、日文、`™` 等都原样保留。
- **FTP 图标**：打包时按 `/user/appmeta/<TID>/icon0.png` → `/user/appmeta/external/<TID>/icon0.png` → `/mnt/ext0|ext1|usb0|usb1/user/appmeta[/external]/<TID>/icon0.png` 依次找游戏封面，找到就做解锁器图标底图（`appmeta` 里只有 `npbind/nptitle`，以前从那儿取所以永远取不到）。光盘版 / 从未启动过 / 本体已删的游戏仍回退到模板图标。
- **输出目录默认 `<exe 所在目录>\PKG`**，程序启动即创建；输入框支持相对路径（按 exe 目录展开）。

### 变更

- **顶部工具条重做**：拆成两行普通控件，按钮带边框和悬停反馈（原来是一个 ToolStrip，窗口一窄后面的控件就掉进溢出菜单）。`...` 改为「浏览..」，输出路径框可以直接点进去编辑，改动即时生效。
- **模板路径固定**为 exe 同目录的 `template/`，不再提供手动输入（相对路径跟着程序走，换机器不会失效）。
- **Release 包改为完整版**：`orbis-pub-cmd.exe`、`CONTENTS.zip` 等模板文件随包提供，解压即可打包，不需要再去上游仓库自己找。

## [v1.0.3] - 2026-11-12

合集类游戏（一个 Title ID 下挂多个奖杯集）终于能正常用了，另外修掉了界面符号显示不出来的问题。

### 新增

- **合集游戏可选奖杯集**：打包时从 `npbind.dat` 解析出每个 NPCOMMID 与对应的 service label，写成 `/app0/games.csv` 打进包；解锁器读它决定注册哪一个奖杯集，不再写死 `label=0`。
- **界面按 `□` 切换**：弹出「选择奖杯集」面板，↑↓ 选择、X 确认，切完自动重新注册 context、重数奖杯并刷新列表。列表顶部显示「本包 N 个奖杯集 当前 i/N：NPWRxxxxx_00」。
- 读不到 `games.csv` 时按 `npbind.dat` 兜底；两者都读不到会在启动时自动探测 service label，并把 `open` 的真实错误码写进 `/data/trophy_unlocker.log`。

### 修复

- **`CreateContext 0x80551613`：每个奖杯集只能进一次，切回去必失败**。PS4 对同一个 service label 只允许存在一个 context，旧实现每次切换都新建一对，切回去就被拒。现在每个奖杯集注册成功后保存 `ctx/hdl`，切回去直接复用（日志里是 `reuse game` / `reuse label`）。
- **合集包启动即失败（如 CUSA06133 火影三部曲）**：「3 个 commid + 只打包了第一个 commid 的 TRP」会让系统在启动阶段就挂掉，连日志都写不出来。现在 `npbind` 里有多于一个 commid 时一律不打包 `trophy00.trp`，各奖杯集都走主机 `/user/trophy/conf/` 里已有的定义（与一直可用的 CUSA01399 一致）。单 commid 游戏行为不变。
- **界面 `↑ ↓ → ○ △ □` 显示不出来**：v1.0.2 把字体从 OTF 转 TTF 时丢了整个符号区。已从旧字体把 19 个箭头/几何符号字形转换补回，并确认空心符号（`○ □ △ ◇ ☆`）没被填实。

### 注意

- **必须用本版重新打包**：解锁器是打进包里的，v1.0.2 及更早版本打出的包不会带上新逻辑。
- 只能切到主机上已有奖杯定义（`/user/trophy/conf/<NPWR>`）的奖杯集；某一作如果从未启动过，切过去可能注册失败，先在主机上启动一次该作品即可。
- 公开包按合规不含 Sony 专有文件（`orbis-pub-cmd.exe` / `CONTENTS.zip` 等），首次打包前请按 `template/README.txt` 自行补齐。

## [v1.0.2] - 2026-11-10

- 改用模板 `CONTENTS.zip` 里那份已验证可打包的 `param.sfo` 作基底，只替换 TITLE_ID / CONTENT_ID / 显示名，修掉 `img_create` 报 `unexpected Application Version (APP_VER)`（装过补丁的游戏，appmeta 里是补丁版 SFO）。
- 顺带消掉补丁 CONTENT_ID 的 `HP9000-` 前缀隐患。

## [v1.0.1] - 2026-11-10

- FTP 扫描放行 `CATEGORY=gp`（已打补丁的游戏本体），不再当成补丁包静默丢弃。
- 扫描补上外置盘 `system_data/priv/appmeta/external/`，游戏列表从个位数恢复到约 180 条。
- 界面字体改为 TTF（此版转换时丢了符号区，v1.0.3 已补回）。

## [v1.0.0] - 2026-11-06

首个版本：FTP 扫描主机上的游戏 → 选择 → 生成带奖杯解锁器的 PKG。
