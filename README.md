# KNComfy

Windows 上的 ComfyUI 本地启动器，使用 C#、.NET 10 和 WPF 编写。**0.2.0** 支持接管已有整合包、管理 Git 插件和检查启动时的插件导入错误，可以与原启动器并存。

## 使用

1. 将构建生成的 `KNComfy.exe` 放到整合包根目录，与 `ComfyUI` 文件夹同级。也可以双击后用「选择目录」定位根目录或 ComfyUI 目录。
2. 在工作台确认核心、Python 和 PyTorch 版本。到「启动设置」核对解释器、工作目录、端口与参数。首次使用建议保留两个保护选项。
3. 点击「启动 ComfyUI」，在「运行日志」查看启动输出。收到本机 `/api/system_stats` 的 JSON 响应后即可点击「打开网页」。如果出现节点导入或预启动失败，工作台和环境诊断中会显示提示。
4. 停止前请先完成或取消任务。停止会强制结束本次启动的进程及子进程，关闭窗口时也会询问。不会按进程名或端口终止其他实例。

### 两个默认保护选项

- **禁用自定义节点** 会传递 `--disable-all-custom-nodes`，原插件目录保留。要用已有插件，可在确认可信后取消勾选。插件可能自行执行预启动脚本、联网或改变依赖。
- **独立用户目录** 会将工作流、设置和数据库放在 KNComfy 的本地目录。希望沿用原工作流时可取消勾选，这时 ComfyUI 可写入原用户目录。临时文件始终独立，模型、输入和输出目录仍与原实例共用。

修改立即影响下一次启动。「保存设置」将端口、显存模式、CPU VAE 和上述两个开关按实例保存在 `%LOCALAPPDATA%\KNComfy\<实例编号>\settings.json`。新窗口默认从 EXE 所在位置向上查找整合包。手动选择的其他目录需要重新选择。保存设置不会写回旧启动器。

## 管理自定义节点

请先停止正在使用该目录的所有 ComfyUI，包括其他启动器打开的实例。KNComfy 和同一用户的其他 KNComfy 窗口共用实例锁。**启用、禁用、更新和卸载会改变共享的插件目录**，也会影响其他启动器。只浏览和搜索时不写入插件。

| 操作 | 行为 |
| --- | --- |
| 安装 | 在「自定义节点」粘贴公开 GitHub、GitLab、Gitee 或极狐 GitLab 的两段式 HTTPS 仓库地址，也可选择本地 Git 仓库。只克隆已提交的代码。检查根目录有 `__init__.py` 后再移入 `custom_nodes`，不会自动执行安装脚本。 |
| 更新 | 重新克隆当前分支，在临时目录验证前后版本可快进、已跟踪文件未修改。保留未跟踪数据及禁用状态。分支分叉、固定提交、文件冲突等情况会停止操作。插件自身的 Git 历史、钩子及本地分支随原目录保存在备份中，新目录使用全新克隆。 |
| 启用 / 禁用 | 移除或添加 ComfyUI 原生识别的 `.disabled` 目录后缀。若启动设置仍全局禁用节点，单独启用也不会加载。 |
| 卸载 / 还原 | 将整个目录移入核心目录下的 `.kncomfy/backups`，不删除共享包。通过「备份与还原」恢复版本。若当前有同名节点，先将其备份。备份不自动清理，更新前请预留磁盘空间。 |
| 补装依赖 | 对已启用的插件，手动确认普通 `requirements.txt` 包声明。通过整合包的 pip 从 PyPI 解析 wheel，再按下载地址与 SHA-256 安装到根目录 `.kncomfy/libraries`。引入层仅在相应节点启用并且清单匹配时加入子进程的 `PYTHONPATH`。 |

需要 Git for Windows，默认查找系统安装和当前用户的标准安装目录。没有 Git 来源的本地目录可启停、备份和还原，不提供自动更新。当前不处理子模块、单文件插件、任意脚本、源码构建、带条件标记的特殊依赖或私有索引。依赖补装拒绝替换 Torch、Triton、NumPy、pip 等关键包。独立目录可避免直接改写整合包 Python，但所有节点仍共享同一进程，版本冲突仍可能发生。安装第三方代码前请核实来源。

## 特定整合包的兼容依赖

当 Python 3.12、Torch 2.8.0+cu129、Transformers 5.27.1、PEFT 0.17.0、Diffusers 0.34.0 和 huggingface_hub 2.9.0 同时存在时，部分插件会因旧版依赖导入已移除的 `HybridCache` 或 `FLAX_WEIGHTS_NAME` 而失败。仅针对该组合，可在整合包根目录执行下列命令。

```powershell
.\Install-Compatibility.ps1
```

脚本从 PyPI 官方文件站下载固定的 PEFT 0.22.0、Diffusers 0.44.0、triton-windows 3.4.0.post21（CPython 3.12 Windows x64），逐个校验 SHA-256 并解压到根目录 `.kncomfy/compat-v1`。可用 `-WheelDirectory` 指定已下载的 wheel 文件夹。不会运行 pip 或修改原有软件包。已安装时无须重复执行。

KNComfy 只在检测到上述组合且未全局禁用节点时启用这组依赖。停机后移走 `.kncomfy/compat-v1` 即可撤回。仓库不包含第三方包。验证范围为启动、节点注册和 API 响应，未验证全部模型推理、显存优化或可选加速库。

## 兼容和边界

识别 `ComfyUI/main.py`、当前选择目录中的 `main.py` 和根目录 `.app_path` 的简单子目录名。按顺序检查以下解释器位置。

- 整合包根目录中的 `python\python.exe`、`python_embeded\python.exe`、`python_embedded\python.exe`
- 核心或整合包根目录中的 `.venv\Scripts\python.exe`、`venv\Scripts\python.exe`

可选读取旧配置 `.launcher/preference.json` 的 `args.cpu_vae`，仅作为首次使用的默认值。无须安装旧启动器。不会加载它的补丁包、更新器或镜像配置。启动参数使用独立参数列表，绑定 127.0.0.1，子进程从限定的环境变量启动。依赖自定义 PATH、代理、API 密钥或外部工具的节点可能需要另外配置。

扫描阶段只读本地版本、节点文件、Git 来源主机和依赖元数据，检查回环端口是否可绑定。节点数量按目录统计，不代表成功载入的数量。日志只保留在内存中。打开界面不启动 Python，启动后由 ComfyUI 及其依赖执行本地代码。独立用户目录不提供系统级沙箱，只应启动可信整合包。

当前没有全新安装 ComfyUI、自动更新核心、环境重建或遥测功能。请保留原环境和备份。本版本面向支持上述启动参数的 Windows ComfyUI 版本。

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
