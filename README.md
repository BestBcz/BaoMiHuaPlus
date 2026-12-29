# BaoMiHua+

网易爆米花 Windows 增强插件。可调整播放缓冲、标记片头片尾、整理本地收藏，也能自定义海报墙和深浅色主题。

**适用环境**　Windows 10 / 11 x64，网易爆米花 PC 客户端 **1.2.6**。插件随启动器加载，不改写客户端安装目录。

[下载最新版](https://github.com/BestBcz/BaoMiHuaPlus/releases/latest) · [更新日志](https://github.com/BestBcz/BaoMiHuaPlus/releases) · [使用指南](https://github.com/BestBcz/BaoMiHuaPlus/blob/main/docs/usage.md)

## 第一次使用

1. 退出正在运行的爆米花。下载发布页附件里的 `BaoMiHuaPlus-v…-bmh1.2.6.zip`，完整解压到一个可写的独立目录。
2. 双击 `LaunchBaoMiHua.vbs` 启动。若找不到客户端，把 `BaoMiHua.exe` 拖到 `LaunchBaoMiHua.cmd` 上。
3. 打开 **设置 → 扩展插件 → BaoMiHua+ 增强插件**，看到插件版本号即表示加载成功。

想继续用原来的图标启动，可运行一次 `Install.cmd`。它会备份并调整找到的官方快捷方式。移走或删除插件前，先运行 `Uninstall.cmd` 恢复快捷方式。

## 常用操作

展开插件面板后，可直接切换主题、打开媒体库或检查更新。默认显示「播放与缓冲」。从左侧选择其他分类，窄窗口用下拉框切换。

| 想做什么 | 在哪里操作 |
| --- | --- |
| 搜片、收藏、检查重复文件或缺集 | **打开媒体库** → 扫描更新。展开作品即可设置分类和标签。核对结果仅作提示，不会移动或删除影片。 |
| 调整海报显示 | **海报墙** → 勾选即生效。「显示画质角标」包含分辨率、IMAX、片源和估算总码率。三个显示开关在旧配置中默认关闭，全新安装默认开启。调整宽度、列数和间距后点「应用布局」。 |
| 标记或跳过片头片尾 | **片头片尾** → 开启智能跳过，再到播放页添加标记。剧集自动跳过和快进学习需单独开启。 |
| 改缓冲策略、查看播放状态 | **播放与缓冲** → 选择策略。播放时按 `F9` 切换诊断面板。 |
| 查演员的其他作品 | **演员作品** → 建立本地索引，然后点详情页里的演员或导演头像。 |
| 调整网盘连接或更换缓存盘 | **百度网盘** 管理多连接和字幕请求。**缓存与清理** 管理播放临时文件和海报图片。 |

## 更新与排障

- **升级插件**　点「检查更新」，选择立即重启或下次启动生效。插件面板打不开时可运行 `CheckUpdate.cmd`。
- **海报空白**　按 `Ctrl+Shift+R` 重试。文件信息缺失时，插件会尝试为屏幕内的电影和剧集补查详情，仍无法确认的字段会留空。
- **更新失败**　查看插件目录的 `BaoMiHuaPlus_update.log`。若提示需要手工恢复，先保留原目录和备份，按[恢复说明](https://github.com/BestBcz/BaoMiHuaPlus/blob/main/docs/usage.md#更新与恢复)处理。

收藏、跳过标记和可选的 TMDB 凭据保存在 `config.json`，媒体索引保存在 `actor_index.json`。迁移时请备份这两个文件，勿公开分享配置、备份或未经检查的日志。

## 开发与许可

使用 .NET 8 SDK 和本机客户端程序集[构建插件](https://github.com/BestBcz/BaoMiHuaPlus/blob/main/docs/usage.md#从源码构建)。测试方法见[验证说明](https://github.com/BestBcz/BaoMiHuaPlus/blob/main/tests/README.md)。

本项目采用 [MIT 许可](LICENSE)，供个人学习与合法使用。发布包不含官方客户端程序，不提供会员、认证或 DRM 绕过功能。
