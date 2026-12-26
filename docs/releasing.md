# 发布 Windows x64 和 ARM64 版本

GitHub 是版本和源代码的主仓库，CNB 仅镜像公开安装包、校验文件和版本说明。镜像仓库自动生成的源代码压缩包只含镜像说明。

## 打包和签名

1. 修改 `App/MyDouyin.csproj` 的三段式版本号。每次发布都使用新版本号，预览版也要递增。
2. 在有发布密钥的 Windows 用户下运行下列命令。双引擎安装包和签名清单在 `dist` 中。

```powershell
.\build.ps1 -WithMpv
.\Packaging\Build-Installer.ps1 -WithMpv
.\build.ps1 -WithMpv -Arch arm64
.\Packaging\Build-Installer.ps1 -WithMpv -Arch arm64
```

3. 创建 GitHub Release 草稿，以三段式版本号作为标签，例如 `1.3.1`。如果要使用其他标签，请在打包时用 `-ReleaseTag` 提供完整标签。预览版还需传入 `-Preview` 并在 GitHub 勾选 Pre-release。
4. 从 1.7.0 起，发布前必须同时上传以下四个附件。构建 ARM64 需安装 Visual Studio C++ ARM64 交叉编译工具、对应 Windows SDK 库和 7-Zip。

   | 架构 | 安装包 | 签名清单（可用版本化别名） | CNB 正式 / 预览通道 |
   | --- | --- | --- | --- |
   | x64 | Douyin_Desktop-Setup-v1.7.0-x64.exe | update.json（update-1.7.0.json） | stable.json / preview.json |
   | ARM64 | Douyin_Desktop-Setup-v1.7.0-arm64.exe | update-arm64.json（update-1.7.0-arm64.json） | stable-arm64.json / preview-arm64.json |

   版本化别名中的版本号与安装包一致。同时上传两种名称时优先验证不含版本号的清单。签名绑定完整标签、预览标记、文件名、字节数和 SHA-256。缺件或校验失败时，在写入 CNB 前中止。旧版允许单架构，缺少签名时保留对应通道原清单。同步脚本只镜像已发布附件，不在 Actions 上生成签名。

5. 检查 [同步任务](https://github.com/yyckn/douyin-desktop/actions/workflows/mirror.yml) 和 [CNB 最新正式版](https://cnb.cool/yyckn/douyin-desktop/-/releases/latest)。发布或编辑 GitHub Release 可触发任务，补同步时从 main 手动运行并输入原始标签。已发布的同名安装包若内容不同，任务会拒绝覆盖。下架版本需同步处理 CNB 的版本和对应通道清单。

## 签名与权限

- 本机使用 Windows CNG 非导出型 ECDSA P-256 用户密钥 `yyckn.douyin-desktop.release.v1`。公钥位于 `App/UpdateKey.txt`。换机器或重装系统前需规划密钥轮换。没有对应密钥时仍可构建，无法生成有效清单。不要把旧的 `update.json` 配给新安装包。
- 1.3.0 在镜像上线前已发布，使用 `Packaging/update-1.3.0.json` 固定清单，不改动原发布附件。
- GitHub Actions 使用仓库 Secret `CNB_RELEASE_TOKEN`，仅授予 `yyckn/douyin-desktop` 的 `repo-release:rw`。到期前在 CNB 续建同范围令牌，更新 Secret 后确认同步成功，再撤销旧令牌。切勿把令牌放进客户端或提交到仓库。
- CNB 的 `updates` 是清单专用预发布标签，按上表提供各架构正式版及预览版清单。从 1.3.1 起，检查版本和下载都优先使用用户选择的更新源，默认使用 CNB，失败后尝试另一个源。CNB 的版本发现依赖签名清单，发布时务必上传两份清单。
- 本地回归检查可运行 `dotnet run --project Tests/Updates/Updates.csproj`。设置 `RELEASE_TAG` 环境变量后，运行 `node Packaging/Mirror.mjs --verify-only` 可下载并检查公开附件，不写入 CNB。
