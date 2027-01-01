using System;

namespace PkgStudio
{
    internal enum GameKind
    {
        Game,
        Update,
        Dlc,
        Unknown
    }

    internal class GameItem
    {
        public string Source;        // "PKG" / "FTP"
        public string Origin;        // 文件路径或远端目录
        public string RootUrl;       // FTP 根，如 ftp://192.168.1.10:2121/
        public string CacheDir;      // PKG 导入时解出来的目录（懒加载其余文件用）
        public string Title;
        public string TitleId;
        public string ContentId;
        public string AppVer;
        public string Category;

        public GameKind Kind = GameKind.Unknown;

        public byte[] Param;
        public byte[] Nptitle;
        public byte[] Npbind;
        public byte[] Trophy;        // 主 TRP（取 trophy00，没有则取编号最小的）
        public System.Collections.Generic.List<byte[]> Trophies;  // 包里全部 trophyNN.trp（合集可能多个）
        public string TrophyError;   // FTP 源主机上缺少有效 TROPHY.TRP 时的原因（非空则列表标红提示）
        public byte[] Icon0;         // 游戏自己的 icon0.png，用作解锁器图标的底图

        // 奖杯注册风险自检（TrophyCheck.Analyze 填充）：0 正常 / 1 注意 / 2 高风险。
        // 用来在导入源头就提示「哪些游戏打包后可能注册不上奖杯、需要主机先有奖杯定义」。
        public int RegRisk;
        public string RegShort;      // 列表状态列用的简短后缀
        public string RegDetail;     // 完整说明（多行，悬停/弹窗/日志用）
        public System.Collections.Generic.List<string> RegWarnings = new System.Collections.Generic.List<string>();

        // 通过主列表右键「修复 npbind…」把坏/全 0 的 npbind 换成了外部正确的 npbind.dat。
        // 打包时直接用替换后的 it.Npbind；FTP 补齐也据此避免把修复冲掉。
        public bool NpbindRepaired;
        public string NpbindRepairSource;

        // FTP 源专用：主机 /user/trophy/conf/<NPWR>/TROPHY.TRP 的检查结果
        public bool HostTrophyDefsChecked;
        public System.Collections.Generic.List<string> HostMissingTrophyDefs = new System.Collections.Generic.List<string>();

        public bool Usable
        {
            get { return Kind == GameKind.Game; }
        }

        /// <summary>
        /// 打包必需的两个文件。TRP 是可选的：多 commid / 多奖杯组的游戏本来就走
        /// no-trophy-trp（靠主机 /user/trophy/conf/ 里已有的定义），没有 TRP 也能出包。
        /// 以前把 Trophy 也算进来，导致 trophy 不从 00 开始（只有 trophy01/02）的包
        /// 被判成缺件、已读到的 param/nptitle/npbind 被整个丢掉，再转去走打不开的 orbis。
        /// </summary>
        public bool FilesLoaded
        {
            get { return Nptitle != null && Npbind != null; }
        }

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case GameKind.Game: return "游戏";
                    case GameKind.Update: return "更新";
                    case GameKind.Dlc: return "DLC";
                    default: return "未知";
                }
            }
        }

        public string StatusText
        {
            get
            {
                if (Kind == GameKind.Game)
                {
                    if (!string.IsNullOrEmpty(TrophyError))
                        return "缺少奖杯文件（不可打包）";
                    if (RegRisk >= 2 && !string.IsNullOrEmpty(RegShort))
                        return "可打包 ⚠ " + RegShort;
                    if (RegRisk == 1 && !string.IsNullOrEmpty(RegShort))
                        return "可打包（" + RegShort + "）";
                    return "可打包";
                }
                if (Kind == GameKind.Unknown) return "类别无法识别，不可用";
                return "不可用（" + KindText + "不能做奖杯包）";
            }
        }

        /// <summary>CATEGORY 是 param.sfo 里的两位代码：gd 本体、gp 更新、ac 附加内容。</summary>
        public static GameKind KindOf(string category)
        {
            if (string.IsNullOrEmpty(category))
                return GameKind.Unknown;

            switch (category.Trim().ToLowerInvariant())
            {
                case "gd": return GameKind.Game;
                case "gp": return GameKind.Update;
                case "ac": return GameKind.Dlc;
                case "gdd": return GameKind.Dlc;
                case "gdk": return GameKind.Dlc;
                case "gda": return GameKind.Dlc;
                default: return GameKind.Unknown;
            }
        }
    }
}
