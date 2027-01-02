# 发布 Windows x64、x86 和 ARM64 版本

GitHub 是版本和源代码的主仓库，CNB 镜像公开安装包、更新清单、校验文件和版本说明，另有独立的 .NET 运行时发布。镜像仓库自动生成的源代码压缩包只含镜像说明。

## 打包和签名

1. 修改 `App/MyDouyin.csproj` 的三段式版本号。每次发布都使用新版本号，预览版也要递增。
2. 在有发布密钥的 Windows 用户下运行下列命令。双引擎安装包和签名清单在 `dist` 中。

```powershell
foreach ($arch in 'x64','x86','arm64') {
    .\build.ps1 -WithMpv -Arch $arch
    .\Packaging\Build-Installer.ps1 -WithMpv -Arch $arch
}
```

3. 创建 GitHub Release 草稿，以三段式版本号作为标签，例如 `1.8.1`。如果要使用其他标签，请在打包时用 `-ReleaseTag` 提供完整标签。预览版还需传入 `-Preview` 并在 GitHub 勾选 Pre-release。
4. 发布 1.8.1 三架构版时，在同一份草稿中上传下表的三个安装包和对应的三份清单。构建前准备好 Visual Studio C++ x86/x64 工具、ARM64 交叉编译工具、对应 Windows SDK 库和 7-Zip。

   | 架构 | 安装包 | 签名清单（可用版本化别名） | CNB 正式 / 预览通道 |
   | --- | --- | --- | --- |
   | x64 | Douyin_Desktop-Setup-v1.8.1-x64.exe | update.json（update-1.8.1.json） | stable.json / preview.json |
   | x86 | Douyin_Desktop-Setup-v1.8.1-x86.exe | update-x86.json（update-1.8.1-x86.json） | stable-x86.json / preview-x86.json |
   | ARM64 | Douyin_Desktop-Setup-v1.8.1-arm64.exe | update-arm64.json（update-1.8.1-arm64.json） | stable-arm64.json / preview-arm64.json |

   版本化别名中的版本号与安装包一致。同时上传两种名称时优先验证不含版本号的清单。签名绑定完整标签、预览标记、文件名、字节数和 SHA-256。从 1.7.0 起 x64 和 ARM64 都是必需的，早期单架构版本仍可补同步。x86 安装包和清单可以同时省略以兼容历史版本；只上传其中一个或校验失败时，在写入 CNB 前中止。客户端按当前进程架构更新，x86 客户端在 64 位系统上也只取 x86 包。同步脚本只镜像已发布附件，不在 Actions 上生成签名。

5. 检查 [同步任务](https://github.com/yyckn/douyin-desktop/actions/workflows/mirror.yml) 和 [CNB 最新正式版](https://cnb.cool/yyckn/douyin-desktop/-/releases/latest)。发布或编辑 GitHub Release 可触发任务，补同步时从 main 手动运行并输入原始标签。已发布的同名安装包若内容不同，任务会拒绝覆盖。下架版本需同步处理 CNB 的版本和对应通道清单。

## 单独发布 .NET 10 运行时

1. 在[微软 .NET 10 下载页](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)的 **.NET 运行时** 一栏选择 Windows **x64、Arm64 安装程序**，如提供 32 位版，再加入 **x86 安装程序**。使用同一个正式补丁版本，保留原文件名。例如：

   - `dotnet-runtime-10.0.16-win-x64.exe`
   - `dotnet-runtime-10.0.16-win-arm64.exe`
   - `dotnet-runtime-10.0.16-win-x86.exe`（可选）

2. 在 [GitHub Releases](https://github.com/yyckn/douyin-desktop/releases) 从 main 创建一次 `dotnet-10` 标签及同名 Release。标题可用「.NET 10 运行时（首次安装）」。勾选 **Set as a pre-release**，不要设为 Latest，先传齐各架构的文件再发布。这里的预发布标记仅用于区分依赖和应用版本，**运行时本身仍是正式版**。工作流只读 GitHub，不能替你修改 Latest。
3. 后续编辑同一个 Release，添加新版本的附件后保存。脚本按补丁号数值选最新版本；该版本必须同时包含 x64 和 Arm64，如有同版本 x86 也会一并验证和同步，不混用不同补丁版本。若只增删附件未触发任务，在 [Mirror release to CNB](https://github.com/yyckn/douyin-desktop/actions/workflows/mirror.yml) 手动选择 main，填 `dotnet-10` 并运行。勾选 `verify_only` 则仅校验、不写 CNB。
4. 运行时文件按 GitHub SHA-256 和[微软发布元数据](https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json)中对应架构的 SHA-512 双重校验。两者都通过才向 CNB 写入，CNB 的 `dotnet-10` 始终为非最新的预发布，正文及 `SHA256SUMS.txt` 只列本次选择的文件。保留旧的版本化附件，不覆盖内容不同的同名安装包。

运行时不需要抖音安装包或 `update*.json`，不写 `updates` 通道，也不会参与最新应用版本的判定。SDK、Desktop Runtime 和其他附件不在同步范围内；放在普通应用 Release 里的运行时也不会同步。

## 签名与权限

- 本机使用 Windows CNG 非导出型 ECDSA P-256 用户密钥 `yyckn.douyin-desktop.release.v1`。公钥位于 `App/UpdateKey.txt`。换机器或重装系统前需规划密钥轮换。没有对应密钥时仍可构建，无法生成有效清单。不要把旧的 `update.json` 配给新安装包。
- 1.3.0 在镜像上线前已发布，使用 `Packaging/update-1.3.0.json` 固定清单，不改动原发布附件。
- GitHub Actions 使用仓库 Secret `CNB_RELEASE_TOKEN`，仅授予 `yyckn/douyin-desktop` 的 `repo-release:rw`。到期前在 CNB 续建同范围令牌，更新 Secret 后确认同步成功，再撤销旧令牌。切勿把令牌放进客户端或提交到仓库。
- CNB 的 `updates` 是清单专用预发布标签，按上表提供各架构正式版及预览版清单。从 1.3.1 起，检查版本和下载都优先使用用户选择的更新源，默认使用 CNB，失败后尝试另一个源。CNB 的版本发现依赖签名清单，发布时务必为每个架构上传对应的清单。
- 修改工作流或镜像脚本并推送 main 时，只运行离线测试，不上传附件。使用 Node.js 24.2+ 可在本地运行 `node --test Tests/Mirror.test.mjs`。
- 本地回归检查可运行 `dotnet run --project Tests/Updates/Updates.csproj`。设置 `RELEASE_TAG` 环境变量后，运行 `node Packaging/Mirror.mjs --verify-only` 可下载并检查公开附件，不写入 CNB。
