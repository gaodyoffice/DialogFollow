# DialogFollow

> 让「打开 / 另存为」对话框自动跳到你在资源管理器里最后待的那个文件夹。
> 单文件 exe（约 32 KB），常驻后台、无界面；标准对话框和 Qt 自绘对话框（如 WPS 的「插入图片」）都支持。

![icon](dialogfollow.png)

---

## 它解决什么问题

```text
你在 D:\项目\2026\报告 里整理文件
→ 打开 Word，另存为
→ 默认停在 C:\Users\你\Documents（程序自己记得的旧目录）
→ 手动点四五层目录才到地方
```

装了这个之后：

```text
另存为对话框一出现（或你切回它）→ 已经在 D:\项目\2026\报告
```

---

## 安装

### 方式一：Scoop（推荐）

```powershell
scoop bucket add mybucket https://github.com/gaodyoffice/mybucket   # 已加过可跳过
scoop install dialogfollow
dialogfollow          # 启动；第一次运行会自动写开机自启
```

### 方式二：手动

1. 到 [Releases](https://github.com/gaodyoffice/DialogFollow/releases) 下载最新 `dialogfollow-x.y.z.zip`；
2. 解压出 `DialogFollow.exe`，放到一个固定目录（例如 `%LOCALAPPDATA%\Programs\DialogFollow\`）；
3. 双击运行一次 —— 它会自己写开机自启（见下一节）。

> 需要 .NET Framework 4.8：Windows 10 1809 之后自带，不用额外安装。

---

## 开机自启：运行一次就够

**是的，第一次运行会自动写入开机自启**，你不需要手动配置：

```text
HKCU\Software\Microsoft\Windows\CurrentVersion\Run\DialogFollow
  = "…\DialogFollow.exe"
```

行为细节：

| 情况 | 结果 |
|---|---|
| 第一次运行 | 写入自启项，日志记一行 `自启：已写入 HKCU Run → …` |
| 已在自启项里但路径不同（比如换了安装位置） | 更新成当前 exe 的路径 |
| 想本次不写自启 | `DialogFollow.exe --no-autostart`（若已有条目会被移除） |
| 想永久关闭 | 删掉那条注册表值即可；之后只要不再用 `--no-autostart` 启动，下次运行又会写回来 |

只写这一条注册表值，不建服务、不加计划任务、不写其他位置。

---

## 怎么确认它在工作

```powershell
Get-Process DialogFollow | Select-Object Id, Path
```

正常输出里 `Path` 指向你安装的那份 exe 就对了。

---

## 日志

与 exe 同目录的 `dialogfollow.log`（超过 512 KB 自动裁到最近 300 行）。

| 日志行 | 含义 |
|---|---|
| `启动；等资源管理器与对话框事件。` | 进程起来了 |
| `自启：已写入 HKCU Run → …` | 首次运行写了自启 |
| `记住资源管理器目录: D:\x` | 你切到了资源管理器某个目录 |
| `记住资源管理器目录(导航): D:\x\y` | 在同一个窗口里换了目录（定时器补的事件） |
| `已写入路径: D:\x → 窗口 4A0816` | 成功跳转 |
| `Qt 文件对话框 … 目标框 id=… name=…` | 命中的是自绘对话框（WPS 这类） |
| `Qt 窗口 … 不像文件对话框（title=…），跳过` | 判定不是文件对话框，**故意不动**（防止往普通输入框里写字） |
| `窗口 … 不像文件对话框，跳过` | 标准窗口但不是文件对话框 |
| `前台事件异常: 类型 消息` | 偶发 COM/UIA 异常，一般无害 |

---

## 行为与边界

会做的：

- 标准 Windows 对话框（`#32770`）——记事本、Office 类；
- Qt 自绘对话框（类名 `Qt*`，如 WPS「插入图片」）——通过 UI Automation + 模拟粘贴实现；
- 同一个资源管理器窗口里换目录也算（600ms 定时器补事件）。

不会做的：

- 网络路径（`\\NAS\…`）、`此电脑` 等虚拟位置；
- 「选择文件夹」类对话框（当前版本）；
- 极端情况下连 UI Automation 都拿不到控件的程序。

安全设计：

- 只对"看起来像文件对话框"的窗口动手（标题含 打开/保存/插入/选择，或同时有取消+确认按钮且有输入框）；
- 同一对话框 + 同一路径只写一次；
- 30 分钟以前的资源管理器记录不采用。

---

## 参数

| 参数 | 作用 |
|---|---|
| `--no-autostart` | 本次启动不写开机自启；已存在则删除 |

---

## 从源码构建

```powershell
git clone https://github.com/gaodyoffice/DialogFollow
cd DialogFollow
powershell -ExecutionPolicy Bypass -File build.ps1
```

用系统自带 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`，引用 GAC 里的
`UIAutomationClient.dll` / `UIAutomationTypes.dll` / `WindowsBase.dll`，不需要 SDK、NuGet 或网络。

产物：`DialogFollow.exe`（内嵌图标）。

---

## 发版（维护者）

```powershell
# 1) 改版本号前先编译
powershell -ExecutionPolicy Bypass -File build.ps1

# 2) 打包
Compress-Archive -Path .\DialogFollow.exe -DestinationPath .\dist\dialogfollow-1.0.3.zip -Force

# 3) 发布
gh release create v1.0.3 .\dist\dialogfollow-1.0.3.zip#dialogfollow-1.0.3.zip --title v1.0.3 --notes "…"

# 4) 更新 Scoop 清单（gaodyoffice/mybucket 的 bucket/dialogfollow.json）
#    version / url / hash 三处；hash 用 (Get-FileHash .\dist\...zip -Algorithm SHA256).Hash.ToLower()

# 5) 本机升级
scoop update; scoop update dialogfollow
```

清单里已配 `checkver` / `autoupdate`，理论上 `scoop checkver dialogfollow` 能自己发现新版本。

---

## 卸载

```powershell
scoop uninstall dialogfollow
Remove-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name DialogFollow -ErrorAction SilentlyContinue
```

手动安装的话，删掉 exe 所在目录 + 上面那条注册表值即可。

---

## 许可

仓库暂无 LICENSE 文件，按"保留所有权利"处理；要分发/修改后分发，先提 issue 说一声。
