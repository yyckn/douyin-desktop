# Windows 10 开始菜单磁贴

普通安装包通过可执行文件旁的 `MyDouyin.VisualElementsManifest.xml` 加载小、中磁贴。构建时不需要安装证书。重新生成图稿可运行 `./Packaging/New-TileAssets.ps1`。

## 可选四档磁贴

要提供宽、大磁贴，安装包还需要包含[带外部位置的签名 MSIX 身份包](https://learn.microsoft.com/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps)。横向图使用抖音图标和「抖音」文字。主程序仍由 EXE 安装器安装。

1. 在构建机安装 Windows SDK。当前用户的个人证书存储中需要有目标设备信任的代码签名证书。证书主题必须与 `App/app.manifest` 和 `Packaging/StartTiles/AppxManifest.xml` 中的发布者一致。首次发布前如需更换发布者，请同时修改卸载脚本中的发布者匹配条件并重新构建。更新清单的签名密钥不能用于 MSIX 签名。
2. 在项目根目录运行以下命令，使用实际的证书指纹。

```powershell
./build.ps1 -WithMpv
./Packaging/Build-Installer.ps1 -WithMpv -TileCertificateThumbprint '<证书指纹>'
```

3. 在 Windows 10 2004 或更高版本上安装后，固定到开始菜单，检查「调整大小」中的四种尺寸，确认只有一个开始菜单入口，并验证从磁贴启动、升级和卸载。注册失败时保留普通快捷方式。Windows 11 跳过身份包注册。

单独运行 `./Packaging/Build-StartTiles.ps1` 可检查身份包内容。未指定证书时产生的未签名包不会装入默认 EXE 安装包。
