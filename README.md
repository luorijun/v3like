# v3like

## 下载预览

[下载 Windows x64 预览包](https://github.com/luorijun/v3like/releases/download/preview/v3like-win-x64.zip) · [构建记录](https://github.com/luorijun/v3like/actions/workflows/preview.yml)

在支持 DirectX 11 的 Windows x64 环境中，完整解压 ZIP 后运行 `monogame.exe`，无需另装 .NET。

## 从源码运行

在 Windows 上安装 .NET 9 SDK，在项目根目录先同步地图资产，再运行项目（如需本地重新构建地图资产，见 [静态资产准备](docs/assets.md)）：

```powershell
./Content/SyncAssets.ps1
dotnet run
```

## todo

- 优化地块掩膜采集算法，减少手动处理数量
    - 通过与主程序无关联的静态入口，实现自动采集地块淹没并更新资产文件
- 显示实际地形，提供手动处理模块，手动校准
    - 手动处理时，保存地块修正数据到数据结构，导出时更新资产文件
