# 静态资产准备

本文供重建或更新静态资产的开发者使用。普通运行直接使用仓库中的资产，无需执行以下步骤。

按本次任务选择流程：

- 更新掩膜或高程：执行“地图资产”，只处理需要更新的项目。
- 增加界面文字：执行“界面字体”，无需准备地图数据或 GMT。

以下命令均在项目根目录的 PowerShell 中执行。

## 地图资产

### 1. 准备环境

先按 [README](../README.md) 准备源码运行环境，再安装 GMT 并加入 PATH。确认 GMT 可用，并记下本次使用的版本：

```powershell
gmt --version
```

### 2. 准备并核对源文件

| 需要更新的资产 | 本地源文件 | 生成产物 |
|---|---|---|
| 掩膜 | `artifacts/surface/earth-mask-01m.nc` | `Content/surface.bin` |
| 高程 | `artifacts/terrain/earth-relief-06m.nc` | `Content/terrain.bin` |

**复现已有资产时**，优先使用留存的源文件，将其放到表中的对应位置，并与文末输入记录核对 GMT 版本和源文件 SHA-256。还需使用对应的代码版本；相同输入不代表不同生成代码会得到相同产物。

**准备新输入时**，执行对应的下载命令。若目录中已有需要留存的历史源文件，先另行保存，再写入新输入。

掩膜：

```powershell
New-Item -ItemType Directory -Force artifacts/surface | Out-Null
gmt grdcut "@earth_mask_01m_g" -R-180/180/-90/90 "-Gartifacts/surface/earth-mask-01m.nc" -V
```

高程：

```powershell
New-Item -ItemType Directory -Force artifacts/terrain | Out-Null
gmt grdconvert "@earth_relief_06m_g" -Gartifacts/terrain/earth-relief-06m.nc -V
```

对本次准备的源文件执行检查，确认 GMT 能读取文件、栅格覆盖全球，并记录 SHA-256。只执行对应资产的命令：

```powershell
gmt grdinfo artifacts/surface/earth-mask-01m.nc
Get-FileHash artifacts/surface/earth-mask-01m.nc -Algorithm SHA256
```

```powershell
gmt grdinfo artifacts/terrain/earth-relief-06m.nc
Get-FileHash artifacts/terrain/earth-relief-06m.nc -Algorithm SHA256
```

重新下载不保证得到历史记录中的同一文件。若校验和不同，应先确认输入变化；作为新输入使用时，更新来源记录，不把它视为已有输入的复现。

### 3. 生成资产

源文件准备完成后，执行对应命令。两项可以独立生成，没有先后依赖。

掩膜：

```powershell
dotnet run -c Debug -- --build-surface artifacts/surface/earth-mask-01m.nc
```

高程：

```powershell
dotnet run -c Debug -- --build-terrain artifacts/terrain/earth-relief-06m.nc
```

等待命令成功结束并输出 `Wrote ...`，确认对应的 `Content` 资产已生成。若命令报错，先处理错误，再进行验证。

### 4. 验证与提交

生成完成后重新构建并启动，使新资产进入运行目录：

```powershell
dotnet run
```

确认游戏能正常加载资产。更新掩膜时检查“轮廓”和“地形”模式；更新高程时检查“地形”模式。重点查看本次预期变化的区域，以及是否出现明显的错位或异常分布。启动和目视检查用于确认接入与显示，不代替地理数据质量验证。

提交前完成以下交接：

- 提交本次更新的 `Content/surface.bin` 或 `Content/terrain.bin`；两项都更新时一并提交。
- 输入有变化时，同步更新本文末尾的来源、GMT 版本、源文件 SHA-256 和引用记录。
- 在版本库外留存对应源文件；`artifacts` 中的源文件和中间文件不随资产提交。下载命令不能代替历史源文件的留存。

## 界面字体

### 1. 准备完整字符集

在 Windows 上使用 Microsoft YaHei 生成字体。收集使用该字体的全部界面文字，保留已有文字并加入新增文字；脚本会重新生成整份字体，不会向旧字体追加字符。

### 2. 生成、验证与提交

将示例中的占位文字替换为完整界面文字后执行：

```powershell
./Content/Gui/BuildFont.ps1 -Text '全部界面文字'
```

重新运行 `dotnet run`，检查新增文字和已有文字是否正常显示、有无缺字或裁切。将 `Content/Gui/font.png` 与 `Content/Gui/font.fnt` 成对提交。

## 当前地图资产的输入记录

以下 SHA-256 对应本地源栅格文件，不是生成的 `.bin` 资产。

### 掩膜

- 来源：GMT `earth_mask_01m_g`，产品说明见 [GMT Earth Mask](https://www.generic-mapping-tools.org/remote-datasets/earth-mask.html)。
- 准备方式：使用上文 `grdcut` 命令生成。
- GMT 版本：6.7.0。
- 源文件：`earth-mask-01m.nc`。
- SHA-256：

```text
051A97A17D868C8C55002861DBFC8526D3B842A4D7B55C43D1BC0476D17FCACD
```

### 高程

- 来源：GMT `earth_relief_06m_g`；源文件元数据标注为 SRTM15_V2.7 经 31.5 km 高斯滤波生成。
- 引用：[Tozer et al., 2019](https://doi.org/10.1029/2019EA000658)。
- 准备方式：使用上文 `grdconvert` 命令生成。
- GMT 版本：6.7.0。
- 源文件：`earth-relief-06m.nc`。
- SHA-256：

```text
08FEB427A4BB72DD56848E5A7B5B3FC4C914DBB3201AFC9227AD1A9C77B93F52
```
