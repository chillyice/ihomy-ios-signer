# ihomy iOS 签名管理器

Windows 当前用户的 WPF 托盘程序，用 xtool 1.25.0 为个人测试手机重签并安装同一份 ihomy IPA。版本取自仓库根目录 `VERSION`，手机 App 的版本取自导入的安装包，两者独立。

## 与 ihomy 的关系

本仓库维护 Windows 签名管理器。配套的 [ihomy 主项目](https://github.com/chillyice/ihomy) 维护手机 App、Web 资源和 IPA 构建。两个仓库可以独立克隆、构建和提交。本机目录约定如下。

~~~
Projects/
├── ihomy/             主项目
└── ihomy-ios-signer/  签名管理器
~~~

- 管理器版本由本仓库的 `VERSION` 独立维护。项目图标使用松绿色门扉与金色钢笔尖，透明原图为 `assets/signer.png`。更换原图后运行 `./build-icon.ps1` 生成 `assets/signer.ico`，再运行 `./build.ps1 -Test` 验证。
- `Releases.cs` 读取主项目的 [iOS 构建工作流](https://github.com/chillyice/ihomy/blob/main/.github/workflows/ios-ipa.yml) 产生的构建信息。修改分支、产物命名或来源校验时，同步核对主项目 `frontend/src/utils/appUpdate.js` 及本仓库 `tests/ReleaseTests.cs`。
- `PackageInfo.cs` 验证 `top.ihomy.app` 和 HealthKit 声明。主项目更改包名或权限时，用新的原始 IPA 运行这里的测试。
- 最初的 19 个文件来自主仓库 `aa535c3c3c33e87aedd5bfeb86e54dffbb235b27` 的 `ios-signer/`，对应本仓库根提交 `229c093`。在同级目录布局下，可用 `git -C ../ihomy status -sb` 查看配套仓库状态。本机另设 Git 别名，在这里运行 `git ihomy-status`，在主仓库运行 `git signer-status`。这些别名只读，保存在各自的本地 Git 配置中。

## 使用

1. 启动 Windows 的 Apple Mobile Device Service、Bonjour 和 Docker Desktop（Linux 容器）。首次用 USB 连接并信任设备。在 iTunes 的设备摘要中启用「通过 Wi-Fi 与此 iPhone 同步」并应用。拔线后点击「刷新连接」，确认出现 Wi-Fi。使用 Apple 设备 App 时在「通用」中启用「接入 Wi-Fi 时显示此设备」。
2. 在「签名账户」给每个个人开发团队设置单独别名，只在 xtool 独立终端输入账号和验证码。原助手可关联 `ihomy-xtool-personal-v1`。同一账户卷应始终登录同一 Apple 账户和团队。重新登录后每部设备须手动安装成功一次。移除账户不会删除 Docker 卷。
3. 在「安装包」中确认可信的 ihomy IPA。程序核对包内标识、结构、arm64 代码和 HealthKit 权限声明。临时签名不能证明来源可信，务必核对发布方和 SHA-256。每天以匿名方式检查官方仓库近期的公开构建，发现新版只提示。
4. 选择「我的设备 → 添加设备」，按设备尾号核对、选择账号并绑定。新设备首次安装须手动确认。原手机可在部署时根据本人确认的一次成功记录初始化，其他设备不会自动加入。更换账户时重新计时。
5. 开启「设置 → 自动续签」和该设备的自动续签。关闭窗口或最小化将隐藏到托盘，双击托盘图标恢复，右键可完全退出。登录 Windows 时从当前用户启动项启动，无需管理员权限。

## 关闭 iTunes 后的无线连接

首次用 USB 开启 Wi-Fi 同步并在管理器绑定后，可以退出 iTunes。保留 Apple Mobile Device Service、Bonjour 和本机 Apple 设备支持组件。管理器不启动 iTunes，不重启系统服务，也不更改网络设置。

1. 电脑保持唤醒，Docker Desktop 已启动。iPhone 和电脑接入同一局域网。解锁手机后，在「我的设备」点「刷新连接」。
2. 每次检测都会查看 Windows 已配对设备列表。缺少已绑定的手机时，`AppleDiscovery.cs` 在限时子进程中短暂订阅 Apple 设备通知，随后重新查询。该步骤依赖本机 Apple 组件提供的接口，失败时仍尝试常规检测。
3. Apple 服务有时只提供 Windows 网卡上的 IPv6 链路本地地址。`WifiResolver.cs` 只处理已绑定的设备，核对网卡、Bonjour 服务和主机的 IPv6，再选取唯一匹配的私有 IPv4。`WifiMux.py` 在本次 Docker 容器的回环地址上适配发现信息，保留原始设备标识和配对验证。每次安装前重新解析，无持久地址缓存。
4. 手机休眠、无线网络隔离或设备没有可用 IPv4 都可能影响连接。此时解锁再刷新，仍不可用就接 USB。显示 Wi-Fi 已连接表示 xtool 已识别设备，实际安装还需要有效的签名账户及设备授权。

## 续签行为

- 每次启动和每 30 分钟按已绑定的 UDID 检测，USB 和 Wi-Fi 都在时只走 USB。成功满 5 天进入续签窗口，按设备逐台重签并覆盖安装。倒计时按上次确认成功加 7 天估计，具体以 Apple 的描述文件为准。电脑睡眠、Docker 不可用、手机锁屏、账号失效或服务异常均可延迟续签。
- 未安装成功不会推迟估算到期日。短暂失败至少冷却一小时，账户和证书异常暂停相关设备，须人工核对。预计不足一天时通过系统托盘提醒。网络发现不等于已获准安装，无法无线连接时请解锁手机并接 USB。
- 只向带确认的撤销证书提示输入 no。xtool 仍可能自行更换已过期的证书和描述文件。请避免多个工具同时管理同一签名环境。个人团队有设备数量及应用配额限制。覆盖安装可能中断正在使用的 App。
- 配置和最近 50 条简要记录存于 `%LOCALAPPDATA%\ihomy\ios-signer`，由当前用户的 Windows DPAPI 保护。IPA 缓存在 Packages，按 SHA-256 固定。Apple 登录会话和签名材料由第三方 xtool 管理，独立 Docker 卷不是针对本机管理员的隔离。请勿分享、清理或重置卷。使用前请了解 xtool 的登录方式及其外部认证服务。

## 构建和验证

Windows x64、.NET Framework 4.8 和含 Roslyn 的 .NET SDK。用 PowerShell 在仓库根运行 `./build.ps1 -Test`。可通过环境变量 `IHOMY_TEST_IPA` 指定本机原始 IPA。测试使用模拟设备和独立临时配置，不执行真实签名。`-Install` 将程序部署到当前用户 Programs 目录并创建快捷方式。

用 `python -B tests/test_wifi_mux.py` 单独测试容器中的地址适配，测试使用本机 Python 3 和模拟数据。运行时适配脚本已嵌入 exe，使用原有 Docker 镜像中的 Python。

依赖本机原签名助手的配套文件、Docker Desktop 的 desktop-linux 上下文和已缓存的固定 Linux 镜像，确切摘要见 Bridge.cs。安装脚本从原助手目录复制校验过的 xtool、Debian 依赖包和可选的 USB 健康权限检查脚本。登录和签名不依赖 Python 主机环境，附加的健康检查工具使用本机 Python 3.14。不要把个人安装包、Apple 资料或 Docker 卷提交到仓库。
