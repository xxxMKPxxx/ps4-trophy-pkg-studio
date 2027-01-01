# PS4 Trophy Pkg Studio

给 PS4 游戏生成「奖杯解锁器」PKG 的 Windows 图形工具。解锁通过系统奖杯管理器
（`sceNpTrophyUnlockTrophy`）完成，带真实时间戳与完成率；支持解锁顺序表（按秒控制节奏）、
中文界面、图标合成，并对多组 DLC 奖杯游戏做了自动适配。

> ⚠️ **注意**：只影响本机数据。奖杯一旦与 PSN 同步即不可逆，动手前建议断网并备份
> `/user/home/<uid>/trophy/`。本项目仅供学习研究，请自行承担使用风险。

## `pkg-studio/` —— 主工具（推荐）

独立 WinForms 应用。

- 左侧表格：把游戏 `pkg` **直接拖进来**（支持多选）或点「导入 PKG」，自动解包并读 `param.sfo`
- 按 `CATEGORY` 分类：`gd` = 游戏（可打包）、`gp` = 更新、`ac` = DLC。
  后两种会标红并注明「不可用」，因为奖杯包只能从本体生成
- 输出目录默认是 **exe 同目录下的 `PKG` 文件夹**（启动即建好），可点「浏览..」改；
  模板固定用 exe 同目录的 `template/`，不提供手动修改，换目录/换机器都不会失效
- **发送到 PS4 安装**（移植自 [Loopayeh/pkg-sender](https://github.com/Loopayeh/pkg-sender) 的 PS4 安装路径）：
  勾选「打包后发送到 PS4 安装」（本次生成的依次全发），或先在右侧「输出文件」里选中 1 个或多个 PKG
  （Ctrl/Shift 多选）再点「发送到 PS4」，直接发给主机装，不用 U 盘/FTP。
  全程局域网 HTTP：电脑端起文件服务（默认 9898，`/pkg` 支持 Range、`/json/pkg.json` 清单 + `/pkg/pkg.pN` 分片），
  主机需开着 **Remote Package Installer**（端口 12800，走 `POST /api/install`）或 **GoldHEN Payload Server**
  （9090/9021/9020，自动注入内嵌 `ps4_dpi_payload.bin` 后由主机回连取安装信息）。电脑 IP 自动选与 PS4 同网段的网卡；
  若主机报 `0x80990033`，检查电脑防火墙是否放行 9898 端口。
- 「修改解锁时间」左侧列表：游戏 / **最后解锁时间** / 编号，**点表头可排序**（再点切换升降序）；可按游戏名、时间、NPWR 搜索
- 「扫描 FTP」把 PS4 上的游戏以同一张表列出
  （同时识别 `CUS*` 游戏与 `XDPX*` 旧解锁器 —— **旧解锁器可直接当提取源再出新包**，
  原游戏 PKG 删了也不用重新下载）
- 打包出的 pkg 文件名保留中文/日文等非英文字符（只把 Windows 不允许的
  `\ / : * ? " < > |` 换成全角，信息不丢）
- 打包只做**等长就地替换**（`TITLE_ID` 9 字符、`CONTENT_ID` 里的同段 9 字符），
  不重建 param.sfo 结构 —— 整体重写会导致 PS4 拒装（CE-34629）
- **trp 文件名按 npbind 服务标签命名**：包内 `sce_sys/trophy/trophyNN.trp` 的编号 NN 必须等于
  npbind 的 NP Service Label（绝大多数游戏是 `0` → `trophy00.trp`；少数单组游戏如 热血物语SP /
  热血三国志 是 `1` → `trophy01.trp`）。编号不一致时系统启动校验直接拒绝，报
  `0x805516F7`（界面 `NP-34940-0`「无法启动应用程序」），eboot 根本不会运行。
- **多组 DLC 奖杯保护**：自动统计 TRP 里的奖杯组数（`GRxxx.PNG` 图标），单组游戏正常
  打包 `trophyNN.trp`（NN = 服务标签）；多组游戏自动不带 TRP，解锁器注册到主机上已生成的奖杯集
  （需该游戏在主机上启动过一次）。多组游戏带 TRP 出包可能导致主机奖杯库出现
  「空记录」，进而全主机奖杯操作报 NP-32339-0
- **奖杯注册风险提醒（源头自检）**：导入 PKG、本地/网盘提取、FTP 补齐时立即检查
  源包是否会导致解锁包装上后「注册不上奖杯」——无有效 TRP、多 DLC 奖杯组、合集多 NPCOMMID、
  npbind 解析异常/label 重复等都算；主列表状态列标橙色 `可打包 ⚠ …`（悬停看完整原因），
  导入后弹窗汇总，提取/打包日志也会输出 `⚠ 奖杯注册提醒`。FTP 源还会核对主机
  `/user/trophy/conf/<NPWR>/TROPHY.TRP` 是否齐全；这类情况一般先在 PS4 上启动一次对应游戏
  （合集需各作都启动过）再打包即可。单奖杯集且主机确认缺定义时，打包前会把包内 TRP 上传到
  主机 `/user/trophy/conf/<NPWR>/` 生成奖杯定义（弹窗确认），之后即可注册，无需先启动游戏
- **npbind 被清空 = 这个包不能用**：有些改版/整合包会把 `npbind.dat` 清成全 0（状态列显示
  `npbind被清空，需原版`）。`npbind` 里的签名（NpCommunicationSignature）是 Sony 私钥签名、
  再用该游戏 nptitle 的标题密钥加密的：自己改编号重算 SHA-1、甚至用 nptitle 密钥重新加密，
  也只能过「能解密」，过不了主机验签（实测 `0x80551686 NPCOMMSIGN_VERIFICATION_FAILURE`），
  会注册出 `CUSAxxxxx_00` 这类非法奖杯集。所以工具**不做修复、不改写 npbind**，只在状态列
  和导入汇总里提示：换该游戏原版（未清空 npbind 的）安装包重新导入即可。
- 顺序表文件按 `trophy_order_<TITLE_ID>.csv` 命名放在输出目录即随包打入
- **高级模式**（顶栏按钮）：移植自 Trophy Unlocker Pro 的「网盘批量提取」，并扩展本地分块按需读取：
  - **网盘批量提取**：每行一条直链或整段 cURL 命令（多行 `\` / `^` 续行自动拼回一行，
    自动拆 URL / `-b` 或 `-H 'Cookie: ...'` Cookie / 行末 `|密码`），支持粘贴与导入 txt、去重；
    对 `.pkg` 直链先 Range 取 1 MB 读条目表，再只下载
    `param.sfo / nptitle.dat / npbind.dat / trophyNN.trp / icon0.png` 及 key3 解密所需的
    `ENTRY_KEYS`，不下载整包即可生成解锁包；对 RAR / ZIP 分卷直链按「下载量(MIB)」只下开头 N MB，
    用内置 `UnRAR.exe` / Deflate 流式解出包内 PKG 的条目表与命中条目，数据不够自动翻倍重试。
    夸克网盘直链必须带 Cookie，整段 cURL 粘进来即可（不带会 412）
  - **本地压缩分块提取**：选中或拖入分卷首卷，自动找齐 `.7z.001` / `.zip.001` / `.z01` /
    `.part1.rar` / `.r00` / `.pkg.001` / `.part1` 等同系列分卷；分块 PKG 走虚拟拼接流随机读，
    压缩包用内置 `native/7za.exe`、`native/UnRAR.exe` 列目录后流式输出，只消费「头部 + 条目表 + 命中条目」
    并立刻终止解压，不整体解压、不落地完整 PKG，读齐即调用 `PkgBuilder` 出包
  - 诊断入口：`--probe-local <分块包首卷> <结果文件> [密码]`、`--probe-remote <直链> <结果文件> [Cookie] [密码]`

构建：`.github/workflows/studio.yml` 在 `windows-latest` 上编译，并把上游
`TrophyUnlocker/Resources` 的 `.gp4` 工程、`orbis-pub-cmd.exe`、`CONTENTS.zip`
与 `icon1.png` 等复制到产物目录的 `template/` 下。
**发布的 zip 是完整版**，解压即可打包，不需要再自己找 Sony 的模板文件
（这些文件来自上游 [PS4_Tools](https://github.com/xXxTheDarkprogramerxXx/PS4_Tools) 的
`TrophyUnlocker/Resources`，仓库源码本身不含）。
下载 Release 里的 `PkgStudio-v*.zip` 即可开始。

## `unlocker-app/` —— 解锁器本体（C，随 PKG 走）

用 OpenOrbis 工具链构建的独立 pkg 应用：`VideoOut` 出画面、`Pad` 读手柄、
`FreeType` 画中文字，链接官方 `libSceNpTrophy` stub。
构建产物为 SCE ELF（`create-fself -out=`），塞进 pkg 当 `eboot.bin`。

奖杯列表每行显示**名称 + 说明**（说明取自 `sceNpTrophyGetTrophyInfo` 的
`OrbisNpTrophyDetails.TrophyDetails`，换行压成空格、按 UTF-8 字符边界截断），
右侧另有一列**奖杯种类**（白金 / 金 / 银 / 铜，颜色按等级区分）。
已解锁的名称为白色、说明为绿色，未解锁的名称和说明都是暗灰色。
屏幕一页 11 条，说明过长时按宽度截断。

等级取自 `OrbisNpTrophyDetails.Unk00`（OpenOrbis 头文件没有命名字段；
数值与奖杯库 `tbl_trophy_flag.grade` 一致：1 白金 / 2 金 / 3 银 / 4 铜），
启动时会把头 8 个奖杯的原始 `Unk00 / Unk01` 写进运行日志便于核对。

**0 号奖杯**：**确认**它是白金（等级 = 1）时，一键解锁的计划里**不排它**（顺序表里写了 0 也跳过）、
手动按 X 也只提示「其它奖杯全解锁后自动获得」——白金不手动解锁，其它奖杯全解锁后系统会自动补发。
没有白金的游戏、以及**等级读取不到**的情况都按普通奖杯处理，可直接按 X 解锁，
一键解锁也会把它排进正常顺序 —— 隐藏奖杯在解锁前通常读不到等级，而隐藏奖杯不可能是白金。

游戏内按键：

| 按键 | 作用 |
|---|---|
| ↑ / ↓ | 移动光标 |
| L2 / R2 | 上下翻页 |
| `X` | 解锁光标处的奖杯 |
| `L1 + ○` | 一键解锁（按顺序表逐个；显示 **当前奖杯 ID**、名称、进度条和真实秒数倒计时；运行中再按 = 停止）。跑完/停止后会**重新读取一次奖杯状态**，完成面板直接显示「白金杯：已解锁 / 未解锁」 |
| `△` | 刷新解锁状态 |
| `□` | 切换奖杯集（仅合集类游戏，包里有多个 NPCOMMID 时） |
| `○` | **不再退出程序**；单独按只弹一条提示，完成界面里仍可退回列表 |

> **关闭应用**：按 **PS 键 → 关闭应用程序**。PS4 的 big app 自己从 `main` 返回会被
> 内核当成异常终止（弹 CE-34878-0），所以界面是常驻的，程序绝不主动 return；
> 启动失败时才会调 `sceSystemServiceKillApp(appid, -1, 0, 0)`（不生成崩溃报告）自行关闭。

### 解锁顺序表

PkgStudio 右键游戏 →「解锁顺序表」，改完生成 PKG，表会随包写进 `/app0/trophy_order.csv`。
一行一个（**延迟单位是秒**）：

```
1,2      # 奖杯ID,延迟秒
2,2
3,5      # 0 号是白金杯时不用写（写了也会被跳过），其它奖杯全解锁后系统自动补发白金
```

- **没有这个文件**：按奖杯 ID 顺序逐个解锁，默认每个间隔 1 秒（白金杯不排进计划）
- **有这个文件**：按文件顺序解锁，每个之后等对应**秒数**；已解锁的自动跳过。
  不写延迟默认 1 秒，上限 600 秒。计时用系统单调时钟，1 秒就是真实的 1 秒
- **中途退出**：下次启动会跳过已解锁的，从第一个未解锁的立即开始，然后按延迟继续
- 界面字体 `font.ttf` 会一起打进 PKG，中文奖杯名可正常显示

### 合集类游戏（一个包多个奖杯集）

《Uncharted: The Nathan Drake Collection》（CUSA01399）这类合集，`npbind.dat`
里挂的不是 1 个而是多个独立 `NPCOMMID`（该作是 `NPWR09798_00` / `NPWR09799_00` /
`NPWR09801_00`）：每块 384B，块内 `+16` 是 **NP Service Label**（ASCII 数字）。
`sceNpTrophyCreateContext` 的第 3 个参数就是它 —— 写死 `0` 时，只有 label
`1/2/3` 的合集会稳定返回 `0x80551626`（请求了不存在的 label）。

`npbind.dat` 是受保护的系统文件：gp4 会把它打进 `sce_sys/`，系统 trophy 服务能读，
但 big app 运行时 `open("/app0/sce_sys/npbind.dat")` 会失败。因此 PkgStudio 在打包时
就把解析结果写成 app0 根目录的 `/app0/games.csv`（每行 `label,label_ascii,NPCOMMID`），
解锁器读它、默认注册第一作。清单读不到时，启动阶段会依次探测 label `0..5` 及对应
ASCII 值兜底，并把 `open` 的真实错误码写进日志。

**打包规则**：`npbind` 里有多个 `NPCOMMID` 时，会自动**不打包** `trophy00.trp`。
主机上只有一个 `TROPHY.TRP`（取的是第一个 commid 的），带进包也只覆盖第一个奖杯集，
其余 commid 没有定义，实测会让应用起不到 `main`（CUSA06133 火影三部曲就是这样）。
不打包 TRP 后，三个奖杯集都走主机 `/user/trophy/conf/` 里各自的定义，
和已验证可用的 CUSA01399 一致。

按 `□` 打开「选择奖杯集」面板，↑/↓ 选、X 确认，会切换 context、重数奖杯并刷新列表。
每个奖杯集只在**第一次**选中时创建并注册 context，之后切换直接复用那对句柄 ——
PS4 对同一个 NP Service Label 只允许存在一个 context，重复 `CreateContext` 会返回
`0x80551613`（实测 1→2→3 之后再切回 1 必失败）。也正因如此，不会启动时就把所有
奖杯集注册一遍，避免在奖杯库留空记录。列表顶部会显示当前是第几个奖杯集及其 NPCOMMID。

> 某个奖杯集如果从没在主机上启动过对应作品，可能还没进系统奖杯库，切换会报
> 注册错误；先在主机运行一次该作品再试。

**界面字体**：`unlocker-app/assets/font.ttf` 为思源黑体 SC 的 TTF 版本。
OTF→TTF 转换时曾丢掉箭头与几何符号区，现已把 `↑ ↓ → ○ △ □` 等字形从原 OTF
轮廓转回 glyf 补入，UI 按键提示可正常显示。

### PKG 显示名与图标

- **显示名**：`奖杯：<游戏名>`。以模板 `CONTENTS.zip` 里那份已验证可打包的
  `param.sfo`（`APP_VER=01.00` / `CATEGORY=gd`）作基底，只等长替换 `TITLE_ID` /
  `CONTENT_ID` 并写入 `TITLE`，不重建 SFO 表结构（避免 CE-34629）。
  这样装过补丁的游戏（补丁版 SFO 的 `APP_VER` 不是 `01.00`）也不会被
  `img_create` 以 `unexpected Application Version` 拒绝。标题空间不够时按 UTF-8
  字符边界裁剪，不会出现半个汉字。
- **图标**：用游戏自己的 `icon0.png` 作底图，中间叠透明奖杯图标（`template/icon1.png`），
  输出 512×512 不带 alpha 的 PNG。本地 PKG 直接从条目表取 `ICON0_PNG`；FTP 导入则在打包时
  按 `/user/appmeta/<TITLE_ID>/icon0.png`、`/user/appmeta/external/<TITLE_ID>/icon0.png`、
  `/mnt/ext0|ext1|usb0|usb1/user/appmeta[/external]/<TITLE_ID>/icon0.png` 依次找
  （`appmeta` 里只有 `npbind/nptitle`，图标不在那儿）；全都没有（光盘版 / 从未启动过）时退回模板图标

## `trophy-unlocker-patch/` —— 给上游 TrophyUnlocker 的补丁（历史方案）

原工具 `newpkgid` 硬编码成 `XDPX30000_00`，所有 Unlocker 抢同一个 Title ID，装第二个就把
第一个顶掉。补丁改成按游戏 Title ID 派生唯一的 `XDPX#####`，多个可以共存。

```bat
git clone https://github.com/xXxTheDarkprogramerxXx/PS4_Tools.git
cd PS4_Tools
build.bat  D:\PS4_Tools
```

也可以直接在 GitHub 上打包：`build windows tool` 这个 workflow 会在
`windows-latest` 上克隆上游仓库、打补丁、用 MSBuild 编译，产物是
artifact **TrophyUnlocker**（整个 `bin\Release` 目录，含运行时依赖 DLL）。

补丁要点：

1. **唯一 Title ID** —— 每个游戏派生 `XDPX#####`，多个 Unlocker 可共存
2. **文件名保留非英文** —— 原实现只允许 `0-9A-Za-z`，中日韩标题会被剥空成 `\.pkg`
3. **修正 csproj 引用** —— 上游仓库源码不完整（缺 `PS4_Tools.csproj` 工程、
   `PARAM.SFO` 的 `HintPath` 是作者本机绝对路径），`apply-patch.ps1 -ReferenceDir`
   改指向 `TrophyUnlocker\bin\Release` 里的预编译 DLL
4. **FTP 端口 1337 → 2121**，扫描目录扩到 `appmeta` 全部位置并写详细日志
5. **SFO 标题按 UTF-8 重写**（`SfoUtil.cs`）—— 默认关闭（实测重写会让 PS4 拒装 CE-34629）

## 目录结构

| 目录 | 内容 |
|---|---|
| `pkg-studio/` | 主工具（WinForms / C#） |
| `unlocker-app/` | 解锁器本体（C，OpenOrbis 工具链，随 PKG 分发） |
| `trophy-unlocker-patch/` | 给上游 PS4_Tools TrophyUnlocker 的补丁（历史方案） |
| `ps4-trophy-plugin/` | 早期 GoldHEN 插件方案（已弃用，仅保留源码） |

## 致谢与引用

本项目的实现建立在这些优秀项目与研究成果之上，向原作者致谢：

- **[PS4_Tools](https://github.com/xXxTheDarkprogramerxXx/PS4_Tools)**
  by [xXxTheDarkprogramerxXx](https://github.com/xXxTheDarkprogramerxXx)
  —— `trophy-unlocker-patch` 的补丁对象（TrophyUnlocker 即出自该项目）；
  其 `TrophyUnlocker/Resources`（`CONTENTS.zip`、`.gp4` 工程、`orbis-pub-cmd.exe`）
  是本工具打包模板的来源，随 Release 的完整包一并提供；仓库源码本身不含这些文件。
- **[OpenOrbis PS4 Toolchain](https://github.com/OpenOrbis/OpenOrbis-PS4-Toolchain)**
  —— `unlocker-app` 的编译工具链（clang/lld 交叉编译、`create-fself` 生成 SCE ELF、
  官方 stub 链接方式）。
- **[GoldHEN](https://github.com/alfhen/GoldHEN)**（SiSTRo 及项目贡献者）
  —— 提供内置 FTP（端口 2121）与 fPKG 安装运行环境。
- **PS4 homebrew 社区** —— SCE ELF / SELF 格式、`libSceNpTrophy`、param.sfo 结构、
  奖杯数据存储布局等公开研究成果，是本项目所有关键判断的依据。
- **[思源黑体 Source Han Sans](https://github.com/adobe-fonts/source-han-sans)**
  （Adobe 与 Google 联合开发，SIL Open Font License 1.1）—— 解锁器界面中文字体
  （仓库内为 SC Bold，`unlocker-app/assets/font.ttf`，经 FreeType 渲染）。
  简繁全覆盖，可自由再分发。

## License

MIT，见 [LICENSE](LICENSE)。其中引用/衍生自上游项目的组件遵循其原许可证；
`orbis-pub-cmd` 等 Sony SDK 工具仅随 Release 的完整包提供，不在本仓库源码范围内。
