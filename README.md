# KNComfy

Windows 上的 ComfyUI 本地启动器，使用 C#、.NET 10 和 WPF 编写。当前版本 **0.1.0** 专注于接管已有整合包，可以与原启动器并存。

## 使用

1. 将构建生成的 `KNComfy.exe` 放到整合包根目录，与 `ComfyUI` 文件夹同级。也可以双击后用「选择目录」定位根目录或 ComfyUI 目录。
2. 在工作台确认核心、Python 和 PyTorch 版本。到「启动设置」核对解释器、工作目录、端口与参数。首次使用建议保留两个保护选项。
3. 点击「启动 ComfyUI」，在「运行日志」查看启动输出。收到本机 `/system_stats` 的 JSON 响应后即可点击「打开网页」。
4. 停止前请先完成或取消任务。停止会强制结束本次启动的进程及子进程，关闭窗口时也会询问。不会按进程名或端口终止其他实例。

### 两个默认保护选项

- **禁用自定义节点** 会传递 `--disable-all-custom-nodes`，原插件目录保留。要用已有插件，可在确认可信后取消勾选。插件可能自行执行预启动脚本、联网或改变依赖。
- **独立用户目录** 会将工作流、设置和数据库放在 KNComfy 的本地目录。希望沿用原工作流时可取消勾选，这时 ComfyUI 可写入原用户目录。临时文件始终独立，模型、输入和输出目录仍与原实例共用。

修改立即影响下一次启动。「保存设置」将端口、显存模式、CPU VAE 和上述两个开关按实例保存在 `%LOCALAPPDATA%\KNComfy\<实例编号>\settings.json`。新窗口默认从 EXE 所在位置向上查找整合包。手动选择的其他目录需要重新选择。保存设置不会写回旧启动器。

## 兼容和边界

识别 `ComfyUI/main.py`、当前选择目录中的 `main.py` 和根目录 `.app_path` 的简单子目录名。按顺序检查以下解释器位置。

- 整合包根目录中的 `python\python.exe`、`python_embeded\python.exe`、`python_embedded\python.exe`
- 核心或整合包根目录中的 `.venv\Scripts\python.exe`、`venv\Scripts\python.exe`

可选读取旧配置 `.launcher/preference.json` 的 `args.cpu_vae`，仅作为首次使用的默认值。无须安装旧启动器。不会加载它的补丁包、更新器或镜像配置。启动参数使用独立参数列表，绑定 127.0.0.1，子进程从限定的环境变量启动。依赖自定义 PATH、代理、API 密钥或外部工具的节点可能需要另外配置。

扫描阶段只读本地版本、节点文件、Git 来源主机和依赖元数据，检查回环端口是否可绑定。节点数量按目录统计，不代表成功载入的数量。日志只保留在内存中。打开界面不启动 Python，启动后由 ComfyUI 及其依赖执行本地代码。独立用户目录不提供系统级沙箱，只应启动可信整合包。

当前没有全新安装、自动更新、节点增删、环境重建、自动修复或遥测功能。请保留原环境和备份。首版面向支持上述启动参数的 Windows ComfyUI 版本。

## 构建与测试

需要 Windows x64 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。可以使用系统 SDK，也可将官方 Windows x64 SDK ZIP 解压到项目的 `.dev\dotnet\`。项目内 SDK 优先。构建脚本将 NuGet 缓存与 CLI 配置保存在 `.dev` 中，首次发布可能需要联网还原微软运行时包。

```powershell
# 编译并运行不需要 Python 的检查
.\build.ps1

# 生成根目录的自包含单文件 KNComfy.exe
.\build.ps1 -Publish

# 可选：传入可信的系统 Python，在临时目录启动测试服务，并在 .dev 中渲染五个页面
.\build.ps1 -TestPython (Get-Command python.exe).Source -Render
```

测试服务使用单独生成的脚本，不启动整合包中的 ComfyUI。页面预览可能含本机路径，留在本地即可。也可用支持 .NET 10 的 IDE 打开 `KNComfy.slnx`，主项目为 `src/KNComfy`。

## 提交范围

根目录采用 Git 白名单。提交前用 `git status --short -uall` 和 `git diff --cached --name-only` 复核文件。请勿强制添加现有整合包、嵌套仓库、插件、模型、配置、日志、SDK、预览或发布产物。

## 许可

[MIT + No Capture License 1.1](LICENSE)（`LicenseRef-MITNC-1.1`），使用[许可项目的 1.1 版文本](https://github.com/the-shop/mitnc/blob/v1.1/LICENSE)。本仓库只包含启动器项目，ComfyUI、插件与其他第三方组件各自适用其原有许可。
