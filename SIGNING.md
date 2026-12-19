# 代码签名说明（SIGNING）

本仓库的安装包目前使用**自签名证书**签名（Authenticode），状态为"签名存在，但证书链在未信任的机器上不受信任"。
- 双击安装包时 Windows SmartScreen **仍可能提示**"未知发布者"（自签名证书没有可信链，无法消除该提示）。
- 自签名证书仅用于验证"文件未被篡改"（签名存在且可校验），不提供可信发布者身份。

## 当前证书

| 项 | 值 |
| --- | --- |
| Subject | `CN=Fo-Rimuru BlackSharkCtrl (self-signed)` |
| 类型 | Code Signing (SHA256, 2048-bit) |
| 有效期 | 2029-12-19 到期 |
| 存放 | 本地 `%USERPROFILE%\.blackshark-signing\`（PFX + 密码，**不进仓库**） |
| CI 注入 | GitHub Secrets：`BSX_SIGN_CERT`（PFX 的 base64）、`BSX_SIGN_PASS`（PFX 密码） |

> 私钥只存在本地与 GitHub Secrets 中，不提交到仓库（`.gitignore` 不包含任何证书文件；请注意不要把 `.pfx`/`.b64` 误提交）。

## 构建时签名

本地（需已安装证书到当前用户）：

```powershell
$env:BSX_SIGN_CERT = "$env:USERPROFILE\.blackshark-signing\blacksharkctrl-codesign.pfx"
$env:BSX_SIGN_PASS = "<密码>"
cd BlackSharkCtrl-Installer
pwsh -File build-installer.ps1 -Version 1.0.1
```

脚本会自动：
1. 有 `signtool.exe` 时用 `signtool sign /fd sha256 /tr http://timestamp.digicert.com /td sha256 /f ... /p ...`
2. 没有 signtool 时回退到 PowerShell `Set-AuthenticodeSignature`
3. 签名状态允许 `Valid`（已信任）或 `UnknownError`（自签名链不受信任）——只要签名写入成功即通过

## 让本机临时信任自签名证书（可选）

```powershell
certutil -user -addstore Root "$env:USERPROFILE\.blackshark-signing\blacksharkctrl-codesign.cer"
```

（`Import-Certificate` 到 Root 会弹安全确认框；无 UI 环境请用 certutil。）
其他机器需要各自导入 `.cer` 到"受信任的根证书颁发机构"才能把状态变为 Valid —— 所以自签名只适合本机自用/测试。

## 换成受信任的签名（消除 SmartScreen）

真正的"未知发布者"提示消除需要**受信任的代码签名证书**，二选一：

1. **SignPath Foundation（免费，开源项目）**：https://signpath.org/foundation
   - 要求：项目使用 OSI 认可的开源许可（本项目 MIT ✓）、公开仓库、维护者申请。
   - 流程：注册 SignPath 账号 → 提交 Foundation 申请（填写仓库地址、许可证、用途）→ 审核通过后：
     - 在 GitHub 安装 SignPath GitHub App / 添加 `signpath` workflow
     - 在仓库 Settings → Secrets 增加 `SIGNPATH_API_TOKEN`、`SIGNPATH_ORGANIZATION_ID`、`SIGNPATH_PROJECT_SLUG`、`SIGNPATH_POLICY_SLUG`、`SIGNPATH_SIGNING_CERTIFICATE`
     - 将 build workflow 的签名步骤替换为 SignPath 的 action（示例见 SignPath 文档）
   - 项目 `.github/workflows/build.yml` 当前使用自签名证书；申请通过后把签名步骤替换为 SignPath 的 `signpath/github-action-signpath` 即可，构建步骤（`build-installer.ps1`）无需改动。
2. **购买商业代码签名证书**（OV/EV，需身份验证/付费）：拿到 PFX 后直接复用现有 `BSX_SIGN_CERT`/`BSX_SIGN_PASS` 环境变量与 GitHub Secrets 即可生效（EV 证书还可直接改善 SmartScreen 信誉）。

## 校验

```powershell
Get-AuthenticodeSignature .\BlackSharkCtrl-Setup-1.0.1.exe | Format-List Status, SignerCertificate, StatusMessage
```
