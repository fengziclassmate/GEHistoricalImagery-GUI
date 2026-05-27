# GEHistoricalImagery — GUI 汉化定制版 🗺️

> 基于 [Mbucari/GEHistoricalImagery](https://github.com/Mbucari/GEHistoricalImagery) 的二次开发版本。
> 原项目是一个优秀的跨平台历史遥感影像下载工具，支持 Google Earth 和 Esri Wayback 数据源。
> 本仓库在此基础上增加了**图形界面、中文支持、区域形状下载**等实用功能。

---

## ✨ 新增功能

| 功能 | 说明 |
|------|------|
| 🖥️ **WPF 图形界面** | 告别纯命令行操作，GUI 可视化操作 |
| 🇨🇳 **完整汉化** | 界面、提示信息全部中文化 |
| 📐 **区域形状下载** | 支持 KML/KMZ 区域文件，按自定义形状裁剪下载 |
| 🗑️ **缓存清理工具** | 一键清理本地缓存，节省磁盘空间 |
| 🧠 **改进的缓存管理** | 更智能的缓存策略，避免重复下载 |

## 🚀 快速开始

### 方式一：直接使用 Release 版本

从 [Release 页面](https://github.com/fengziclassmate/GEHistoricalImagery-GUI/releases) 下载最新稳定版，直接运行 `GEHistoricalImagery.Gui.exe`。

### 方式二：从源码构建

```bash
git clone https://github.com/fengziclassmate/GEHistoricalImagery-GUI.git
cd GEHistoricalImagery-GUI/src/GEHistoricalImagery.Gui/
dotnet restore
dotnet build -c Release
```

> 需要安装 [.NET 8.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) 和 [GDAL](https://gdal.org/)。

## 📋 原始命令行用法

原项目提供四个核心命令（`info`、`availability`、`download`、`dump`），详细介绍请参考 [docs/](docs/) 目录下的文档：

- [info](docs/info.md) — 查询指定地点的影像信息
- [availability](docs/availability.md) — 查询指定区域的历史影像可用日期
- [download](docs/download.md) — 下载历史遥感影像（GeoTiff 格式）
- [dump](docs/dump.md) — 将历史影像瓦片导出到文件夹

[更多关于区域定义 →](docs/regions.md)

## 🛠️ 技术特点

- 基于 `.NET 8.0` / `WPF` 开发
- 跨平台 CLI 支持（Windows / macOS / Linux）
- Google Earth 与 Esri Wayback 双数据源
- 并行下载 + 本地缓存 + 自动替换不可用瓦片
- GeoTiff 输出 + 坐标重投影

## 📄 许可证

本项目基于 [MIT License](LICENSE) 开源。

## 🔗 相关链接

- [原项目 GitHub](https://github.com/Mbucari/GEHistoricalImagery)
- [详细文档](docs/)
