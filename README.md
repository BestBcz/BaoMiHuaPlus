# BaoMiHua+ (网易爆米花 PC 端无侵入增强插件)

面向 **网易爆米花（BaoMiHua / Filmly）Windows 客户端 v1.2.6** 的轻量级运行时功能增强插件。

通过 .NET 8 官方支持的 `DOTNET_STARTUP_HOOKS` 机制在启动时注入并通过 [Harmony](https://github.com/pardeike/Harmony) 进行内存补丁，**不修改官方安装目录下的任何文件，不破坏原始数字签名，不涉及任何破解或权限绕过**。不想使用时直接通过原官方快捷方式启动即恢复原版。

---

## 核心功能

### 1. 播放缓存增强 & 缓存目录自选
- **自选缓存存储目录（默认 C 盘）**：在爆米花「设置」页面底部的 **BaoMiHua+ 增强设置** 中，可一键选择任意磁盘文件夹，统一重定向播放临时缓存（FFmpeg `ffcache*`）与海报图片缓存（`ImgCache`），避免高码率原盘撑爆 C 盘；支持一键恢复默认（C 盘）、打开目录及清理残留临时缓存。
- **可调预缓冲时长**：解除官方固定的 120 秒提前缓冲上限，支持在设置页自由调节最大提前缓冲时长（**60 ~ 1200 秒**，默认 300 秒）以及缺水暂停/恢复阈值（默认 2 秒 / 8 秒）。
- **百度网盘多线程流池加速（`stream_pool`）**：官方播放内核仅对 115 网盘开启了 `UseHttpStreamPool`，插件支持为百度网盘原画直链启用该多连接流池（设置页可随时开关）。
- **进度条已缓冲范围指示**：在播放器进度条轨道上实时叠加浅蓝色预缓冲条，直观展示当前已提前缓存的位置。
- **内置监控浮层快捷键**：播放界面随时按 **`F9`** 或 **`Ctrl + Shift + D`** 呼出/隐藏播放监控面板，实时查看解码方式、码率、网速、缓冲秒数、内核磁盘缓存命中、`ffcache` 体积及目标磁盘剩余空间。

### 2. PC 端海报墙空白修复
针对 PC 端常见的大面积海报空白问题进行多项客户端修复：
- **豆瓣图源全域名 Referer 修复**：为 `img1/img2/img3/img9.doubanio.com` 统一补全标准 `Referer: https://movie.douban.com/` 请求头并确保下载完成后正确触发 UI 刷新回调。
- **图片完整性校验与原子写入**：落盘前校验 JPEG / PNG / GIF / BMP / WebP / AVIF 等图片魔数，拒绝将异常 `text/html` 页面误写入缓存；采用临时文件原子替换防止损坏；启动时自动清理 0 字节或已损坏的旧缓存。
- **防丢队并发下载 & 线程安全**：移除原版队列满或等待超时即静默丢图（不再回调）的缺陷，改为每域名 10 并发、全局 32 并发且支持指数退避重试，同时修复内部缓存字典跨线程读写竞态。

### 3. 影视详情页演员关联作品
- 在**电影详情页**和**剧集详情页**中，直接点击任意演员或导演头像，即可弹出关联作品窗口：
  - **我的媒体库中的相关作品（零配置即用）**：自动记录浏览过的影片演职员信息至本地 `actor_index.json`，也支持在弹窗或设置页一键「扫描媒体库建立演员索引」全库建索引；点击 **「打开详情」** 可直接跳转到对应影片详情页播放。
  - **TMDB 全部参演 / 执导作品（可选增强）**：在设置页或弹窗内填入免费的 TMDB API Key（兼容 v3 Key 与 v4 Bearer Token），即可拉取该演员完整中文作品表，并自动用绿色 **`库中可播`** 徽标高亮你网盘库中已有的影片；未入库影片支持一键复制片名或打开 TMDB 页面。

---

## 适用版本与环境

- **操作系统**：Windows 10 / 11 (x64)
- **目标版本**：网易爆米花 Windows 客户端 **`1.2.6`**（由于主程序部分内部方法存在混淆，官方升级后需重新核对补丁点）
- **运行依赖**：无需额外安装 .NET SDK（直接复用网易爆米花自带的 .NET 8 运行时）

---

## 快速使用（预编译版）

1. 从 [Releases](../../releases) 下载最新压缩包并解压到任意目录（路径不含特殊限制）。
2. 双击 **`LaunchBaoMiHua.vbs`**（无黑框窗口）即可启动增强版网易爆米花。
   - 启动器会自动依次通过注册表卸载项、桌面/开始菜单快捷方式、常见安装路径查找本机的 `BaoMiHua.exe`。
   - 若安装在非常规目录未自动检测到，会弹出文件选择框让你手动选择一次 `BaoMiHua.exe` 并自动记忆到 `baomihua_path.txt`。
   - 你也可以直接把 `BaoMiHua.exe` 拖放到 `LaunchBaoMiHua.cmd` 上启动。
   - 若检测到官方版爆米花已在后台运行，启动器会自动提示是否重启以加载插件。
3. （可选）双击 **`CreateDesktopShortcut.vbs`**，自动在桌面生成带官方图标的 `BaoMiHua+` 快捷方式。
4. 启动后点击左下角 **「设置」** 滚到底部，即可看到 **「BaoMiHua+ 增强设置」**。

---

## 目录结构

```text
BaoMiHuaPlus/
├── LaunchBaoMiHua.vbs          # 推荐：无黑框通用启动器
├── LaunchBaoMiHua.cmd          # 命令行 / 拖放启动器
├── LaunchBaoMiHua.ps1          # 核心自动探测与注入脚本
├── CreateDesktopShortcut.vbs   # 一键创建桌面快捷方式
├── src/
│   └── BaoMiHuaPlus/
│       ├── BaoMiHuaPlus.csproj
│       ├── StartupHook.cs                  # DOTNET_STARTUP_HOOKS 入口与依赖解析
│       ├── ModBootstrap.cs                 # Harmony 补丁总控
│       ├── ModConfig.cs                    # 便携配置与进程 TEMP/TMP 重定向
│       ├── ModLog.cs                       # 本地日志记录
│       ├── Helpers/
│       │   └── FolderDialogHelper.cs       # 原生 Win32 IFileOpenDialog 目录选择
│       ├── Services/
│       │   └── ActorIndexService.cs        # 本地演职员索引 & TMDB 作品查询
│       └── Patches/
│           ├── CachePathPatches.cs         # 海报缓存目录重定向与空间统计
│           ├── PlaybackCachePatches.cs     # 预缓冲策略、百度流池、进度条缓冲条、F9 HUD
│           ├── PosterWallPatches.cs        # 海报墙下载队列、Referer 与魔数校验修复
│           ├── ActorFilmographyPatches.cs  # 详情页演员点击与作品关联弹窗
│           └── SettingsUiPatches.cs        # 设置页 BaoMiHua+ 面板注入
└── dist/                       # 编译产物（BaoMiHuaPlus.dll + 0Harmony.dll，不入库）
```

---

## 从源码编译

前置要求：
- 已安装 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- 本机已安装网易爆米花 PC 端 v1.2.6（编译时需要引用其安装目录中的程序集，不拷贝进产物）

在仓库根目录执行：

```powershell
# 如果爆米花安装在默认路径（C:\Program Files\Netease\BaoMiHua 或 D:\Netease\BaoMiHua）：
dotnet build src\BaoMiHuaPlus\BaoMiHuaPlus.csproj -c Release

# 如果安装在自定义路径，请通过 -p:BaoMiHuaDir 指定：
dotnet build src\BaoMiHuaPlus\BaoMiHuaPlus.csproj -c Release -p:BaoMiHuaDir="E:\YourPath\BaoMiHua"
```

编译产物将生成在 `dist\` 目录下的 `BaoMiHuaPlus.dll` 和 `0Harmony.dll`。

---

## 常见问题

- **启动后设置页没看到「BaoMiHua+ 增强设置」？**
  - 请先确认没有残留的官方版 `BaoMiHua.exe` 进程在后台运行（使用本仓库的 `LaunchBaoMiHua.vbs` 会自动提示重启）。
  - 查看同目录下的 `BaoMiHuaPlus.log` 排查日志。
- **使用百度网盘播放某些影片出现断流？**
  - 可在「设置 → BaoMiHua+ 增强设置」中关闭 **百度网盘多线程流池加速（stream_pool）** 后重试。
- **配置与数据保存在哪里？**
  - 默认便携保存在插件所在目录（`config.json`、`actor_index.json`、`BaoMiHuaPlus.log`、`baomihua_path.txt`）；若插件目录不可写，则自动回退到 `%LOCALAPPDATA%\BaoMiHuaPlus`。

---

## 免责声明

- 本项目为第三方开源学习与体验增强工具，与广州网易计算机系统有限公司无任何关联。
- 本项目不包含任何网易爆米花官方程序文件，不修改官方二进制文件，亦不提供任何形式的授权绕过、会员破解或 DRM 解除功能。
- 仅供个人学习、研究与自用体验优化，请遵守相关软件的用户协议与法律法规。
