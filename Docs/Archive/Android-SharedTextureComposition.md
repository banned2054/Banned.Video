# M8.5　Android Vulkan 与 OpenGL ES 共享纹理合成

**状态：M8.5 主线验收已通过并归档（2026-12-29）。Skia 三槽直采已收编入 `Banned.Video.Avalonia`（单 TFM `net10.0`），`EnableAndroidSharedTexture` 已切为 Android EGL 下默认 `true`（保留非 Android、非 EGL、能力缺失与运行故障自动回退 `CpuReadback`）。仅剩受设备条件限制的仅 GLES 3.0、GLES 2.0 回退与 16 KB 页设备补验，已转入 [PLAN.md §5](../../PLAN.md#deferred-items)。** 最新结果见 §6.4。阶段顺序见 [PLAN.md](../../PLAN.md)。

## 1. 目标与边界

全屏输出保持 3008×1743 物理像素，播放 1920×1080、30 fps 的 M8 样本。保留普通 `VideoView`，上层 Avalonia 控件可独立刷新、裁剪、响应触摸。目标是消除最终图像的整帧 GPU → CPU 回读和位图重传。允许一次 GLES 全屏采样绘制和 Avalonia 正常合成，分别计量。软解帧上传、驱动内部搬运和系统合成不计入这项零 CPU 拷贝声明。

- Vulkan 1.1 继续执行完整视频管线，保留 FP16 中间结果和最后的抖动。首轮共享输出限 SDR RGBA8。GLES 不重复做色调映射、缩放或抖动。
- 沿用 M8 软解、时钟、队列及丢帧策略。M12 的字幕解析、M14 的 MediaCodec → Vulkan 硬解输入独立验收。叠加测试只需要模拟字幕和运动文本。
- 使用 Avalonia 12.2.1 公开接口，不要求定制框架。保持单包接入、现有公开 API 和 Windows DXGI 路径。禁止自动切换到遮挡 UI 的原生子窗口。

## 2. 已有证据与待证假设

| 来源 | 观察 | 对设计的影响 |
| --- | --- | --- |
| [M8 真机记录](M8-VideoDecoding.md#android-readback-performance) | 25079RPDCC，Android 17，ARM64，4 KB 页。18 秒 540 帧。1080p 回读平均 29.42 fps，536 帧交付。全屏平均 22.48 fps，410 帧交付、130 帧跳过 | 交付点为控件位图写入完成。未测物理屏幕帧率，需重跑同包对照 |
| 既有性能记录 | 全屏 RGBA8 约 21 MB/帧。回读中位数 37.91 ms，其中缓存失效与复制约 21.04 ms | 30 fps 间隔为 33.33 ms，优先去掉回读。不能直接相减预测新帧率 |
| 前次真机探测摘要，临时日志已清理 | Mali-G925-Immortalis MC12。Avalonia Vulkan 枚举出 VulkanOpaquePosixFileDescriptor，但 OPAQUE_FD 信号量能力为空，已试 RGBA8/BGRA8 图像组合返回 VK_ERROR_FORMAT_NOT_SUPPORTED | 旧稿的 OpaqueFD 方案在该设备上停止推进。保留已有实验代码供对照，不由此推断其他 GPU 或 Linux 的能力 |
| EGL 探测与本地程序集检查 | EGL 报告 img=[]、sem=[]。OpenGlCompositionInterop 另有共享 GL 上下文路径，仍要求可取得合成互操作对象并能创建共享上下文 | 分别实测共享上下文、AHB 导入、双向 SyncFD。任何一项都不能从句柄列表推断 |

## 3. 数据流与接入点

```text
FFmpeg 软解 → Vulkan 上传与画质管线 → 最终抖动写入 AHB 绑定的 VkImage
                                               ↓ 生产完成 SyncFD
                                      EGLImage → GLES 纹理
                                               ↓ 一次全屏绘制
                              Avalonia 提供的 FBO → 合成视觉层
                                               ↓
                                 视频 + 字幕 + 弹幕 + 控制面板
```

GLES 读完共享纹理后向 Vulkan 交还消费完成 SyncFD。FBO 中的结果由 Avalonia 管理，源槽位的复用依赖 GLES 采样完成。UI 重绘不应重新解码视频或反复消费同一张栅栏。

| 模块 | 实施职责 |
| --- | --- |
| Banned.Video.Sandbox.Android | 原型分别强制 EGL、强制回读，记录实际 UI 后端。现有 App.cs 优先 Vulkan，单独记录原配置的对照。最终只在本应用启动配置决定后端顺序 |
| Banned.Video.Vulkan | VulkanContext 负责设备扩展和组合探测。共享目标负责分配 AHB、绑定 VkImage、布局与队列所有权、导入导出栅栏、排空。原生边界集中在互操作层 |
| Banned.Video.Core | 优先复用 ISharedTextureProbe、ISharedFrameSubmission 和共享目标生命周期。缺失的逐帧交接能力用内部可选契约表达，保持无图形 API、无 UI 依赖 |
| Banned.Video.Avalonia | VideoView.Composition 选择呈现路径，复用 SharedCompositionHost 的代次、诊断和排空语义。Android 适配只经 Core 交接资源，在正确的 GL 上下文内完成 EGLImage 导入与绘制，不引用 Vulkan 类型 |
| Banned.Video.Tests | NUnit 覆盖能力选择、状态迁移、异常释放与旧路径回归。模拟结果与真机证据分开记录 |

原型先使用独立的 `OpenGlControlBase`，在 `OnOpenGlInit`、`OnOpenGlRender`、`OnOpenGlDeinit` 和上下文丢失回调中验证生命周期。正式接入优先用 `TryCreateCompatibleGlContextAsync`、`ICompositionGlContext` 和 `CompositionDrawingSurface` 接到现有视觉层。只使用公开的纹理租用与提交接口，不依赖框架内部实现，也不更改 VideoView 的基类。正式路径须重跑原型验收。

### 内部交接契约草案

| 时机 | 交接内容 | 约束 |
| --- | --- | --- |
| 附着 | 目标代次、尺寸、格式、槽号、原生缓冲区引用 | 每槽一次，明确借用与持有期。消费者需要跨期保存时先取得独立引用 |
| 发布 | 代次、槽号、帧序号、PTS、生产完成栅栏 | 同一帧只领取一次，发布失败由生产端收回 |
| 归还 | 同一代次、槽号、帧序号、消费完成栅栏或未采样状态 | 拒绝重复归还和跨代写入。未采样时仍需处理生产完成和所有权恢复 |
| 分离 | 停止发布、撤销未领取帧、等待在途帧和资源释放 | 消费端退出后调用 DetachSharedTargetAsync，成功前不重新附着旧引擎 |

AHB 引用按槽长期持有，SyncFD 按次移交。现有 SharedTextureSlotExport 的 OpaqueFD 字段不承载逐帧 SyncFD。热路径复用槽位和记录，避免逐帧分配、闭包及字符串日志。

### 3.1 并行实施接口（内部，待实现）

生产端维护 Core 与 Vulkan。消费端维护 Avalonia 内的 GL 适配和控件。验收端维护 Sandbox.Android、专项 NUnit 与设备记录。原型从 Avalonia 内部入口接入沙盒，避免为了测试公开 Core 契约。先完成 §4 第一关，确认同槽往返后再开通播放器。

在 `Banned.Video.Core.Services` 约定内部 `IAndroidSharedTextureEngine : ISharedTextureRenderEngine, ISharedFrameSubmission`。以显式接口实现隔离平台能力。下表为双方约定的方法签名。

| 方法 | 调用约束 |
| --- | --- |
| `bool ProbeAndroidSharedTexture(out string? error)` | 只探测生产端。缺能力返回 false，探测故障另带非空原因。宿主单独检查当前 EGL 上下文 |
| `void AttachAndroidSharedTarget(int pixelWidth, int pixelHeight, int bufferCount)` | 内部入口允许 1 槽验证、3 槽正式运行。保留公开 SharedTextureTargetRequest 的 2～4 槽校验。通过 GetSharedTextureSlots() 借用 AHardwareBuffer 的 TextureHandle，格式 R8G8B8A8UNorm，至消费者释放后方可分离 |
| `bool TryTakeAndroidFence(SharedTextureFrameToken token, out long serial, out int readyFd)` | 仅在 RenderSharedFrame(out skipReason) 返回有效令牌后立即调用一次。成功移交生产 FD，-1 仅表示已满足。失败时无移交，由生产端隔离未交付槽并排空，宿主停止本代提交 |
| `void ReturnAndroidFrame(SharedTextureFrameToken token, long serial, bool sampled, int doneFd)` | 入口接管非负 FD，即使拒绝过期归还也负责关闭。未采样传 false、-1，生产端仍需确认自身提交完成。已采样传 true 和消费 FD，若导出失败传 true、-1 并隔离。此方法替代 CompleteSharedFrame，禁止双重归还 |

引擎侧串行处理上述调用。每次领取生成正数递增 serial，按引擎实例、Generation、SlotIndex、serial 核对归还，避免同代同槽迟到回调。宿主将播放帧号、PTS 与本次领取关联，GL 交还和合成交付独立记账。领取后任何异常均在清理路径归还一次，尚未转交 EGL 的生产 FD 由领取方关闭。即使中途退出也先处理已归还但尚未导入的消费 FD，确认消费者 GPU 完成后才释放资源。换尺寸采用排空、DetachSharedTargetAsync、重新附着。

专项测试应覆盖单槽连续复用后旧 serial 再次归还、FD 0、已满足生产栅栏、导入失败、未绘制取消、绘制后导出失败、消费栅栏尚未等待即分离。逐项断言槽状态、引用数和 FD 接管或关闭次数。首关记录同槽 300 次实际写入、采样、归还计数与帧号核对结果，另列合成和屏幕证据。设备能力缺失与实现错误分别记录。

### 3.2 GLES 3.0 兼容基线

共享呈现和探针均只使用 OpenGL ES 3.0 核心功能及下列互操作扩展。顶点和片元着色器使用 `#version 300 es`，以 `sampler2D` 采样 RGBA8 的 `GL_TEXTURE_2D`。接受更高版本上下文，无需 GLES 3.1、3.2 或外部 OES 采样器。按 [Android NDK 原生 API](https://developer.android.com/ndk/guides/stable_apis) 从 `libGLESv3.so` 加载 `glBindSampler` 等 ES 3.0 入口。

Avalonia 12.2.1 的 Android `RenderingMode` 只选择后端。默认 EGL 配置依次尝试 GLES 3.0、2.0，共享上下文沿用显示配置。每次上下文初始化或重建时，先在当前上下文核对 GLES 类型和实际 `GL_VERSION`，再保存 ES 3.0 状态或调用其入口。记录版本和纹理尺寸上限，检测实际 FBO 完整性。探针的 300 帧 × 8 行采样图集高 2400 像素，超限时分批验证，避免把图集限制误判为共享能力缺失。

| 路径 | 必需能力与调用验证 |
| --- | --- |
| AHB 导入 | 当前 EGLDisplay 支持 `EGL_ANDROID_get_native_client_buffer`、`EGL_ANDROID_image_native_buffer`、`EGL_KHR_image_base`，当前 GL 上下文支持 `GL_OES_EGL_image`。实际创建、绑定、采样并销毁 EGLImage |
| 双向 SyncFD | `EGL_KHR_fence_sync`、`EGL_ANDROID_native_fence_sync`、`EGL_KHR_wait_sync`。实际创建和销毁栅栏、服务端等待、刷新并导出 FD |

逐项核对扩展名和所用函数地址。当前 KHR 路径依赖带后缀的入口，只有单独实现并验证对应核心入口及参数类型后，才能接受等效 EGL 核心能力。纯 GL 色块测试可独立运行。非 EGL 宿主、低于 GLES 3.0、共享上下文不可用、必要扩展或入口缺失、目标尺寸超限或互操作验证失败时，探针记录具体失败项，播放器按 §M8.5.3 安全回退到 `CpuReadback`。不强制改变宿主配置，不降低应用整体兼容范围。

## 4. 实施顺序与停止条件

### M8.5.1　先验证宿主和驱动

- [ ] 记录设备、系统、驱动、页大小、APK 哈希、实际 UI 后端、GL 版本和物理输出尺寸。先跑纯 GL 动态色块与半透明按钮，确认共享上下文、FBO、刷新和触摸可用。
- [ ] 检查 AHardwareBuffer RGBA8、GPU_COLOR_OUTPUT 与 GPU_SAMPLED_IMAGE 组合。分别验证小尺寸和全屏分配，记录实际格式、尺寸、用量与返回码。
- [ ] 查询并启用 VK_ANDROID_external_memory_android_hardware_buffer、VK_EXT_queue_family_foreign、VK_KHR_external_semaphore_fd 及所需依赖。按实际图像参数查询可导入性，按 SYNC_FD 查询二值信号量导入和导出能力。
- [ ] 按 §3.2 核对 GLES 3.0 基线、扩展和实际调用。分别记录仅支持 GLES 3.0 的设备与更高版本设备的结果，验证 GLES 2.0 上下文在调用 ES 3.0 入口前回退。
- [ ] 在同一个 AHB 上完成 Vulkan 写入、GL 采样、GL 归还、Vulkan 再写。交替颜色和帧号至少循环 300 次，检查旧帧、撕裂、错误码和 FD 数量。

任一必要能力缺失时，记录最小复现、失败参数、错误码和回读结果，停止扩大实现。若仅 GL 宿主失败，先查实际 UI 后端与共享上下文。若仅同步失败，可用阻塞等待隔离问题，不能以阻塞版通过验收。

### M8.5.2　共享输出与同步

- [ ] 先建立单槽正确性对照，再使用三个独立槽。全屏三槽约 60 MiB，仅计 RGBA8 有效像素，另测驱动分配、FBO 与中间纹理峰值。
- [ ] 通过 vkGetAndroidHardwareBufferPropertiesANDROID 取得分配大小、内存类型与格式，按实际参数创建外部 VkImage，使用专用分配导入并绑定。直接作为最终颜色附件，验证 RenderPass 写入、通道顺序与方向。
- [ ] 在当前 EGLDisplay 下通过 eglGetNativeClientBufferANDROID、eglCreateImageKHR 和 glEGLImageTargetTexture2DOES 为每槽建立持久纹理。仅在尺寸或上下文变化时重建。检查透明度、上下翻转、重复 sRGB 转换与像素中心。
- [ ] 每槽按下表运行。分别记录 Vulkan 提交完成、GL 采样结束和 Avalonia 提交，禁止用 CPU 回调返回代替 GPU 完成。

| 槽位阶段 | 操作与复用条件 |
| --- | --- |
| 可写 → Vulkan 写入 | 首帧无消费者栅栏。复用时临时导入上次归还的 SyncFD 并在队列提交中等待，执行外部所有权获取和颜色附件布局转换 |
| Vulkan 写入 → 可读 | 用 Vulkan 1.1 屏障完成写入可见性与向 FOREIGN 的释放，外部交接采用 GENERAL 布局。提交信号后导出本次生产完成 SyncFD |
| 可读 → GL 采样 | 导入原生 fence，使用 EGL 服务端等待，再绘制到 Avalonia FBO。恢复宿主依赖的 GL 状态 |
| GL 采样 → 待复用 | 在最后一次采样之后插入 native fence，glFlush 后导出消费完成 SyncFD，交还生产端。下一次写必须等待该栅栏 |

- SyncFD 使用一次性语义，Vulkan 导入使用临时载荷。FD 0 有效。区分无栅栏、已满足和导出错误，按各 API 的返回约定处理负值。
- 每个 FD 记录唯一持有方。传入 EGL 原生栅栏创建时按 EGL 接管规则移交，Vulkan 导入成功后由驱动接管，Vulkan 导入失败时调用方关闭。未交接、取消和重复回调路径逐一测试，禁止重复关闭。独立销毁 EGLSync 对象。
- 无空槽时沿用 GPU 暂忙语义，不阻塞 UI，不覆盖在读槽。未采样帧按实际进度恢复所有权。已采样但无法导出完成栅栏时隔离槽位并排空，禁止直接标记空闲。正常播放禁用逐帧 glFinish、vkDeviceWaitIdle 和 CPU 等待栅栏。

### M8.5.3　接入 VideoView 与回退

- [ ] 按实际宿主选择路径。Android EGL 且完整探测通过才尝试共享。宿主已选 Vulkan、软件后端或共享不支持时保留 CpuReadback，不在控件内重启或强改应用后端。非 Android 平台保持原有策略。
- [ ] 诊断区分实际后端、共享方式、代次、已提交帧、丢帧原因、回读字节与首个失败阶段。仅在成功提交共享结果后报告 GpuShared。对同一失效代次避免逐帧重试。
- [ ] 保持暂停帧和末帧，UI 单独刷新时复用合成结果。测试切源、重绘、快速 resize、旋转、零尺寸、前后台和关闭。延迟回调只能清理自己所属代次的资源。
- [ ] 正常分离先停帧，排空 GPU 访问，在有效 GL 上下文释放纹理和 EGLImage，最后释放 Vulkan 资源及所持 AHB 引用。上下文丢失时禁止在失效上下文调用 GL。不能证明安全排空时隔离旧目标并报告错误，不在旧目标上继续写入。
- [ ] 对可恢复故障完成清理后切回回读。设备失效时按既有重建规则处理，无法安全恢复则明确停帧。模拟部分初始化失败、栅栏导入失败、消费者中途退出和排空超时。

## 5. 验收与默认启用条件

以下数值为本阶段拟定的验收目标，尚无新路径实测结果。

### 5.1 正确性与回归

- [ ] Debug、Release 构建零错误零警告，全量 NUnit 通过。Windows 实机回归共享、回读、直出与关窗排空。Debug 检查 Vulkan Validation Layer，记录是否实际加载及错误、警告数。
- [ ] Release Mono AOT、android-arm64 打包并检查 ABI、原生依赖与独立入口包消费。目标平板运行最终 APK，记录安装包哈希。16 KB 页设备另列，不能用 4 KB 页结果替代。
- [ ] SyntheticTestBench 覆盖彩条、渐变、细线、角标、帧号、8/10-bit 输入与 HDR 转 SDR。与同配置回读对比内容、宽高比、裁剪、方向、明暗和颜色。像素采集独立于性能轮次，保存误差及异常区域。
- [ ] 同屏显示半透明控制栏、字幕、运动弹幕。暂停视频后弹幕和控件动画继续，触摸命中正确，圆角、缩放和旋转无穿透或黑边异常。记录屏幕刷新率和 UI 刷新情况。
- [ ] 至少 20 轮前后台、旋转、重新附着与退出，持续播放至少 10 分钟。记录预热后和排空后的 FD、AHB、在途槽位、帧引用与内存。无持续增长、死锁、黑屏、旧代帧串入和重复释放。
- [ ] 强制能力缺失以及运行中可恢复故障均能回到回读并继续叠加。验证 GPU 暂忙不会触发永久降级。

### 5.2 同机性能对照

复用 [M8 样本与测量说明](M8-VideoDecoding.md#android-readback-performance)，核对样本哈希。先复验 M8 最终 APK，再用同一候选 APK 比较下表各组。固定画质、缩放、时钟和刷新率，记录温度与降频。每组预热一次，交替测量至少三轮，保留每轮原始数据。

| 组别 | UI 与呈现路径 | 目的 |
| --- | --- | --- |
| A | 现有后端顺序，强制回读 | 识别相对现状的变化，记录实际选中后端 |
| B | EGL，强制回读 | 隔离 UI 后端切换的影响 |
| C | EGL，AHB 共享 | 与 B 比较共享收益 |
| D | 同 C，开启三层叠加与交互 | 验证播放器实际负载 |

每组测 1920×1080 和 3008×1743。按唯一视频帧号统计，重复 UI 刷新不计入视频帧。分别记录解码、Vulkan 提交、GL 绘制提交、合成提交、跳帧、末帧及总耗时。回读写入与共享提交是不同计数点，另用系统帧时间线结合可识别帧号检查屏幕输出。无法对应实际显示帧时只报告应用交付率。

- **性能目标**：全屏 C、D 各轮均交付至少 535/540 帧，按实际会话耗时达到 29.5 fps，末帧为 539。报告连续丢帧、帧间隔 P50/P95/P99、各阶段 CPU 耗时和可获得的 GPU 时间。不能用提交耗时代替 GPU 执行时间。
- **路径证据**：C、D 稳态整帧回读次数、回读字节、位图上传次数均为零，记录共享提交和回退次数。检查引擎热路径托管分配，框架开销单列。
- **决策**：正确性、稳定性、回退和性能均通过并核对屏幕输出后，才在已验证的 Android EGL 配置中优先启用。若未达标，保留回读默认值，按 B/C/D 差异定位瓶颈，明确记录未通过项。仅打包成功或显示首帧不能标记 M8.5 完成。

## 6. 交付记录

每次真机验证在本文件追加构建标识、设备与驱动、实际后端、能力矩阵、失败调用、各轮结果和原始证据路径。完成后移入 Docs/Archive，更新 PLAN.md 的里程碑、链接与剩余平台补验项。

| 检查项 | 当前状态 | 证据 |
| --- | --- | --- |
| M8.5.1 宿主与双向同步 | 单槽真机通过 | 见下方 2026-12-15 记录 |
| Skia GLES 直采 | 已收编入 `Banned.Video.Avalonia` 并默认启用；像素对照、条码、32 轮矩阵、10 分钟长稳、故障回退、暂停重绘与 20 轮生命周期均真机通过 | §6.3、§6.4 |
| M8.5.2 全屏三槽与像素正确性 | 6 场景 `SyntheticTestBench` 共享 vs 回读逐像素零误差，144 分区条码零回跳零混帧 | §6.4 |
| M8.5.3 控件、叠加与回退 | 叠加、触摸、暂停重绘、20 轮生命周期、故障注入与默认配置复测均通过 | §6.4 |
| 同机性能、生命周期与跨平台回归 | 32 轮 A/B/C/D 矩阵、10 分钟长稳、Windows Debug/NativeAOT 与独立消费者回归均通过；仅剩受限设备项转入 PLAN.md §5 | §6.4 |

### 2026-12-15 单槽原型

Release android-arm64 Mono AOT，`M85Probe=true`，APK SHA-256 为 `63D70A3AE8F275C14F41D271ABC7CD5F5586686B8F3D6733D6B9A86B552346EF`。本地证据在 `artifacts/m85-run/`，包括 repack.log、hash.txt、probe.log 和 final.log（成功进程 27034）。

25079RPDCC，API 37，4 KB 页，强制 EGL，Mali-G925-Immortalis MC12，驱动 v1.r49p1-03bet0.4505ac1771886c7c25f13653ad4cdff7。原型使用 GLES 3.0 核心调用与 GLSL ES 300，加上以下互操作扩展。实际上下文为 GLES 3.2，仅支持 3.0 的设备待验。

- 初始化检查通过并实际导入、同步。GL 需要 GL_OES_EGL_image。EGL 检查 EGL_ANDROID_get_native_client_buffer、EGL_ANDROID_image_native_buffer、EGL_KHR_image_base、EGL_ANDROID_native_fence_sync 和 EGL_KHR_wait_sync。
- Vulkan 检查 VK_ANDROID_external_memory_android_hardware_buffer、VK_EXT_queue_family_foreign、VK_KHR_external_semaphore_fd 和双向 SYNC_FD，单槽 RGBA8 成功。

首次纯 GL 因预期 3008×1743 与实际 3008×1880 不符而停止。改为独立验证参考尺寸，并按页面物理尺寸检查全屏。复测纯 GL 300 帧，中央半透明区域收到 Touch。各轮写入、采样、归还、分区条码与色度方向核对、生产栅栏等待均为 300 次，最终 PROBE_DONE。

| 尺寸 | GPU 暂忙重试 | 每 50 帧 FD 范围 | 排空后 FD |
| --- | ---: | ---: | ---: |
| 640×360 | 0 | 236–239 | 226 |
| 3008×1743 | 8 | 236–238 | 226 |
| 3008×1880 | 13 | 236–238 | 226 |

取证点为应用 FBO 扫描线，未测屏幕实际交付率或三槽播放。

### 6.1　2026-12-15 三槽实测与未解决问题

同上平板，GLES 3.0 / GLSL ES 300 基线，实际 GLES 3.2。单槽包的 `artifacts/m85-run/final.log` 只证明探针通过。以下播放器用 M8 1080p30 样片，540 帧，参考全屏 3008×1743。下列路径均相对本地 `artifacts/`，换机前另存证据。

| 版本 | 无录屏应用交付 | 证据及限制 |
| --- | --- | --- |
| 12 月 14 日 M8 优化回读 | 1080p 536 帧 / 29.42 fps，全屏 410 帧 / 22.48 fps | `m8/readback-opt-1797140777575/Report.md`。全屏失效与复制 21.04 ms，提交至复制完成 37.91 ms。走 CPU 回读，不能当作 Swapchain 直出或硬件带宽极限。M8 最终包签名冲突，未卸载复测 |
| hash5，SHA-256 `E15E01293B1082ACA80E362BB572B71D3DDDCA067136856AA9B5BCCCE9B2281D` | 全屏 A 21.114～21.444、B 22.620～22.851、C 29.572～29.616、D 29.565～29.606 fps | `m85-formal/matrix.csv`、`report.md`，8 次预热、24 次测量。全屏 C/D 六轮 539～540 帧，末帧日志 539，零回读、零回退。B/C/D 的 EGL 标签来自配置，缺独立后端确认。早于超时清理修订 |
| 同步修复包，SHA-256 `6FB581289837FBB75E08E5B5F8F798A69093B885A9FB5B68151DE27369C4F252` | 全屏 C 464 帧 / 25.372 fps，D 435 帧 / 23.799 fps，零回读 | `seqfix1/hash.txt`、`seqfix1/C-perf.log`、`seqfix2/D-perf.log`。各一轮，均未过 §5.2。`seqfix2/C-perf.log` 只到 360 帧，不计 |

hash5 的 `m85-formal/` 另有触摸暂停与恢复、`fail.log`（共享 60 帧后回退一次，末帧 539）、`life.log`（20 次前后台切换，第 21 会话交付 540 帧）。这些结果不能沿用到修复包。触发调查的是 holdB、holdC 均报告 539，但末帧截图匹配 B 539、C 536。

**录屏顺序与局部一致性**　按 `seq/README.txt` 用灰度和绿色通道共同匹配原片，4×3 分区，D 仅用中排避开叠加。三个目录的 verify.cjs 均只在相邻画面至少两个共同分区恰好倒退两帧（`d === -2`）时计回跳，同画面至少两个可信分区帧号不同计混帧。低置信分区排除。录屏无原始时间戳，含重复刷新，无法据此计算面板帧率或排除所有单帧异常。

| 证据 | C 可判定 / 回跳 / 混帧 | D 可判定 / 回跳 / 混帧 |
| --- | --- | --- |
| hash5，`seq/README.txt`、各组 verified CSV | 489 / 64 / 67 | 399 / 28 / 28 |
| 修复包，`seqfix1/verified.txt` | 465 / 0 / 0 | 553 / 0 / 0 |
| 修复包，`seqfix2/verified.txt` | 452 / 0 / 0 | 521 / 0 / 0 |

旧包 95 次混帧均恰差三帧，符合三槽周期。修复包 1,991 个可判定画面未检出上述两帧回跳或混帧，四次末帧截图均匹配 539。以上使用原片，区别于尚未上机的 144 分区条码视频。

**检测盲区。** 复核 seqfix1、seqfix2 的 Cverified.csv 与 Dverified.csv，把条件放宽为相邻记录至少两个共同分区帧号下降（`d < 0`），另有 23 次候选。C 两轮各一次 449 → 90（index 388、373），D 两轮分别 11、10 次 539 → 179。可能是相似画面误匹配，不能据此认定真实回跳，也不能宣称所有倒退均已排除。

**同步假设与工作区**　输入 AHB 的消费 SyncFD 保护 Vulkan 重写。其后独立 GLES 上下文写输出纹理，Avalonia 12.2.1 合成上下文通过 Skia 快照复制。仅凭 glFlush、PresentAsync 完成或 IsReadyForDraw 无法证明跨上下文写入与复制都已在 GPU 完成。旧数据可能来自复制过早或复用过早，两项同时修改，尚未分离因果。

固定池实验中断后核对 `Banned.Video.Avalonia/Presentation/Controls/AndroidCompositionHost.cs` 的 105、155、186～230 行，仍预建输出纹理、按需重建，glFenceSync 后零超时轮询 glClientWaitSync，写完才 PresentAsync，成功后 DisposeAsync 并清空该输出槽。输入三槽保留，输出没有持续复用。逐帧资源周转和等待可能拖慢播放，缺少独立计时。工作区未经本轮打包比对，不能认定与修复 APK 一致。

### 6.2　在 Skia 的 GLES 合成上下文直接采样 AHB（实验步骤）

旧 Skia Vulkan 设想需向 Skia 的 VkDevice 导入 AHB 并处理 Vulkan 同步。该机 OPAQUE_FD 能力查询失败，Avalonia 标准互操作接口也缺 AHB 入口。现有 EGL 路线已经打通 Vulkan → AHB → EGLImage，但还要独立 GLES 绘制和 Avalonia 快照。新分支沿用 EGL，尝试在合成上下文内将 EGLImage 绑定为 GL 纹理，经 GRBackendTexture → SKImage → SKCanvas.DrawImage 绘制，目标是省掉上述中间绘制与快照。驱动是否另作复制、性能收益均待测。

1. **锁定对照。** 先核对当前源码、签名、安装包 SHA-256、样片哈希（见 `m85-formal/report.md`）和屏幕方向。沿用 §3.2 扩展检查、Vulkan 管线、AHB 三槽、双向 SyncFD、generation/serial 和回读降级。只替换消费端，重新验证 EGLDisplay、上下文与资源归属，不能跨上下文直接沿用旧 GL 名称。
2. **单槽能力探针。** 在 CompositionCustomVisualHandler.OnRender 尝试通过 ISkiaSharpApiLeaseFeature 获取实际 GPU 画布与 GRContext，核实公开 API、包依赖、线程、当前 EGLDisplay/EGLContext 及 GLES 后端。先用一张 RGBA8 测试方向、通道、透明度、裁剪和叠加。按租约规则分开原生 GL 操作与 Skia 绘制，保存恢复 GL 绑定和状态，验证 Skia 状态缓存重置。不得持有跨回调画布，核对借用纹理所有权。若无法安全访问同一上下文，停止该分支并回读。
3. **证明归还顺序。** 等待生产 SyncFD 后采样。DrawImage 可延迟执行，须验证 Skia flush/submit 把最后一次读取送入同一 GL 命令流，再插入 EGL native fence、flush、导出消费 SyncFD 交给 Vulkan 等待。不能以回调返回或 SKImage 释放代替 GPU 同步。暂停、末帧和 UI 重绘仍可能采样时保留槽，替换后才归还；池满背压。验证 FD 只转移或关闭一次、拒绝旧代和旧序号。无法取得可靠完成证据时隔离在途槽并降级，禁止超时强行复用。
4. **再做三槽画面验证。** 单槽先按 §6 各尺寸 300 次，再测 C/D。按 `m85-grid/README.md` 运行 `python artifacts/m85-grid/grid.py test`，用 make 生成 1080p30 条码片，按说明重新指定 M8Sample 打包。核实隔离录制工具和显示 ID 后用 `m85-grid/play.ps1`、`grid.py check` 检查横纵 144 分区，报告无效区及覆盖率。离线注入回跳、横向 16 区和纵向 9 区仅验证检测器。另换回原片，在新证据目录复制并核对 `seqfix2/` 脚本的 ADB 地址、裁剪和样片路径，依次运行 `python run.py C D`、`node match.cjs`、`node green.cjs`、`node verify.cjs`。保留原脚本统计以便对照，另检查全部负向帧差，逐项核对原片、录屏和条码对照结果。verify.cjs 不检查末帧截图，需另查 match.cjs、green.cjs 的 holdC、holdD 输出。保留录屏和截图，要求零回跳、零混帧、末帧匹配 539，覆盖不足重测。
5. **最后测性能与稳定性。** 核对 `m85-matrix.ps1`、`m85-extra.ps1`、`m85-summary.py` 中的包、设备及输出目录，避免覆盖旧证据。关录屏，同候选包按 §5.2 两尺寸 A～D 各预热一次、交替三轮。全屏 C/D 每轮 ≥535/540、≥29.5 fps、末帧 539，稳态零回读、零位图上传、零回退。单列 GPU 等待、纹理创建、托管分配和 FD/RSS 趋势。复测 20 轮前后台、尺寸变化、上下文丢失、挂起及导入失败；停止新租用，排空后在所属上下文释放包装对象、GL 纹理和 EGLImage，再释放 AHB。补齐 §5.1、仅 GLES 3.0、低版本回退和 16 KB 页设备验证。未满足门槛前保留默认回读。

### 6.3　2026-12-19 Skia 单槽探针设计与真机结果

仅 Android 沙盒的 `M85SkiaProbe=true` 构建启用。保留 `M85Probe=true` 的独立 EGL 对照，普通播放和入口包不增加 Skia 依赖。由合成线程串行完成 Vulkan 生产、领取、绘制和归还。三种尺寸各提交 300 个独立帧，单槽仅验证一次性绘制，不保留可重绘的已归还帧。

在 `CompositionCustomVisualHandler.OnRender` 内借用 Skia，先借用平台租约导入纹理并等待生产栅栏，释放平台租约后用借用纹理的 SKImage 绘制。再次借用平台租约前提交 Skia 命令，在同一 EGL 上下文发出消费栅栏。按帧采集画布上的分区扫描线，延迟至批次结束核对条码、色度和方向。缺少 GPU 画布、上下文变化、像素不符、缺失栅栏或排空失败均停止。检查 FD 趋势和最终排空，应用画布取证不代表物理屏幕帧率。三槽播放时另行验证暂停、重绘和末帧持有。

#### 构建与取证

使用 `artifacts/m7-android/env.ps1` 的独立工具链，Release、android-arm64、Mono AOT，`M85SkiaProbe=true`，入口为 MainActivity。探针 Activity 单独指定横屏，自动依次运行三个尺寸，无需点击。普通构建保持原方向与后端选择。M8Sample 使用 `artifacts/m8/android-1080p-1797140159283/sample.mkv`，哈希与 §6.1 的 hash5 样片相同，仅用于满足打包要求。实际输入为 320×180 NV12 动态条码，未经 FFmpeg 解码。

本地证据在 `artifacts/m85-skia/`，包在 `artifacts/m7-android/skia-build/bin/Banned.Video.Sandbox.Android/release_android-arm64/`。本地签名 APK 与安装后的 base.apk 均通过 SHA-256 比对。设备 25079RPDCC，API 37，4 KB 页，Mali-G925-Immortalis MC12，驱动与 §6 单槽原型相同。Avalonia 12.2.1、SkiaSharp 3.119.4，实际后端 OpenGL，GLES 3.2。未验证仅支持 GLES 3.0 的设备。

- 初版 `430CBB64260731AC47B55746F7F892EFA43E22433D4B163371CA8FE253D23831`，进程 23965，`build1.log`、`run1.log`、`hash1.txt`。各尺寸 300 帧通过，未加入裁剪叠加断言。
- 最终探针 `6BE13990AE9C2B1448B64E6DD4E3CF24FD16D23BD94C0D1B375B0A0EDC0CF89C`，进程 24671，`build2.log`、`run2.log`、`hash2.txt`。每帧单独借用 SKImage，显式异步提交 Skia 读取后导出消费 SyncFD，随后使用 Avalonia 的 PushClip 和 FillRectangle 绘制透明度 128/255 的白色叠加，检查裁剪内外 RGB，误差容限 2 码。每帧 8 条扫描线，批量读取，累计 7200 条。已核对 APK 内 ARM64 的 Mono、SkiaSharp 与项目 AOT 库。

| 物理尺寸 | 写入 / 等待 / 采样 / 归还 / 核对 | 叠加及裁剪扫描线 | GPU 暂忙重试 | FD 抽样 | 排空后 FD |
| --- | --- | ---: | ---: | ---: | ---: |
| 640×360 | 各 300 | 2400 | 0 | 230～232 | 222 |
| 3008×1743 | 各 300 | 2400 | 3 | 232～234 | 222 |
| 3008×1880 | 各 300 | 2400 | 3 | 233～238 | 222 |

三轮均有 SKIA_READY、AHB_DONE、DRAINED 和 AFTER_DRAIN，最后 PROBE_DONE。解决方案 Debug 和 Release 构建均为 0 警告、0 错误，Release NUnit 1639/1639。普通 Android 与旧 EGL 探针配置另做 Compile 检查，未用这两种配置重新上机。

#### 结论与下一步

已验证本机合成线程可以通过公开租约导入、采样和归还单槽，且随后 Avalonia 仍可正常绘制裁剪叠加。核对位置是合成画布，包含专用取证复制与回读，不用于推断物理面板输出、真实播放性能、稳态分配或驱动内部复制次数。未覆盖异常上下文丢失、持续负载或多槽之间的交错。

下一轮保持生产端三槽，以新旧帧交替和重复重绘验证槽位所有权。单槽探针只画一次即归还，播放时应保留当前帧，等最后一次重绘提交后才允许归还。先核对暂停、末帧、分离和过期回调，再做 144 分区画面验证和无录屏性能矩阵。保留独立 GLES 对照与默认回读。

### 6.4　Skia 三槽播放实验设计

Android 沙盒通过 EGL 活动的 `--ez skia true` 选择 C/D 直采，未选择时保留原来的独立 GLES 对照。UI 线程独占 Vulkan 的提交和归还，合成线程仅操作借用的 AHB、GL 对象和栅栏。每代使用独立视觉对象，在途新帧最多一帧。合成线程确认新帧绘制提交后，UI 才归还被替换帧并向播放器确认交付。保留显示中的槽位和最后一次采样的消费栅栏，重绘更新栅栏，不重复通知播放器。分离须确认合成线程已停止使用旧槽并清理导入资源，无法确认则禁止重用。

单独开启画面检查时从沙盒自己的 Android 表面取样，记录序列、有效覆盖、分区一致性和末帧。性能轮关闭像素取证，按 §5.2 比较两种输出尺寸及叠加负载。记录实际采样位置和不能证明的范围。

#### 2026-12-19 三槽真机结果

同 §6.3 平板，Release ARM64 Mono AOT，`M85Acceptance=true`，安装包 SHA-256 `0BABDEAB0D5B409743996B2A8D7C359662DBAB7E589165915CCA5E113DEE8FE9`。本地 `artifacts/m85-triple/` 保存日志、原始绿色通道、分析脚本和 matrix.csv。额外使用 `--ez pixels true --ez hold true` 时仅以 PixelCopy 采本应用 SurfaceView，320×180，约 22 秒，条码组另加 `--ez grid true`。非物理面板取证。测试结束后比对哈希并清理设备临时采样，未卸载应用。

条码 C 1031 张均可判定，532 个帧号，首次 4。D 1098 张中首张不可判定，其余中部 64 区识别 538 个帧号。两组可判定样本零回跳、零混帧，末帧 539。原片 C/D 分别 1144/1184 张，末帧均最接近 539。匹配存在 360 帧周期歧义，按该周期展开后相邻有效主帧差为 0 或 1。D 的近邻分区检查有 12 个候选集中在第 9 区（零起），该区遮罩后仅剩 10 行，半像素调整后仍有 6 个候选，不能宣称全面排除混帧。保留 near.cjs、half.cjs 及 CSV。补验局部匹配、暂停重绘、生命周期和 GPU 时间。

原片同包关闭取样，各组各尺寸预热一次，再交替三轮。下表为帧数 / 应用交付 fps。

| 尺寸 | 组 | 第一轮 | 第二轮 | 第三轮 |
| --- | --- | --- | --- | --- |
| 3008×1743 | A | 391/21.466 | 389/21.320 | 381/20.860 |
| 3008×1743 | B | 415/22.761 | 417/22.884 | 418/22.894 |
| 3008×1743 | C | 538/29.583 | 537/29.477 | 540/29.623 |
| 3008×1743 | D | 538/29.472 | 540/29.527 | 538/29.461 |
| 1920×1080 | A | 539/29.582 | 538/29.532 | 539/29.606 |
| 1920×1080 | B | 537/29.457 | 535/29.398 | 538/29.545 |
| 1920×1080 | C | 539/29.566 | 540/29.602 | 539/29.625 |
| 1920×1080 | D | 539/29.539 | 539/29.517 | 538/29.468 |

32 轮均确认末帧 539 并排空，C/D 三槽均参与，整帧回读及回退为零。全屏六轮仅三轮满足 29.5 fps。引擎稳态分配记录为零，Skia 适配层仍有分配。D 注入 60 帧故障后回退一次，继续回读 343 帧至末帧并排空。Release 解决方案 0 警告、0 错误，NUnit 1643/1643。

#### 2026-12-29 暂停重绘、生命周期与优化后三槽复验

先在原包（`0BABDEAB...`）上补跑未完成项，证据保存在 `artifacts/m85-triple-extra/`：

- **暂停重绘与末帧保持（`holdD`，`skia=true`）**：触摸命中 `Pause → Resume`，暂停期间 `delivered=122 / last=121` 冻结约 6.87 秒，上层弹幕 `uiTicks` 持续推进（`228 → 637`）。间隔 3 秒截取的 `3008×1880` 原图 `paused1.png` / `paused2.png` 逐像素比对显示：顶部弹幕区 `maxDiff=252`（16,174 像素变化），中部视频区与底部控制栏均 **`maxDiff=0`（0 像素变化）**。恢复后完整播至末帧 539 并排空（`SkiaDrain draws=1830`，`fd=223`，零回读、零回退）。
- **20 轮前后台生命周期（`life`，`D / ref / skia=true`）**：`EglActivity` ↔ `MainActivity` 连续切换 20 轮，第 21 会话播完 539 帧并排空。21 次 `Start` / `SkiaDrain` / `Drained` 一一对应，零回退、零错误；排空后 FD 维持 `213～218`（首 213、末 217），`TOTAL PSS` `517.3～536.3 MB`，`Graphics` `319.8～327.8 MB`，无持续增长。
- **`gfxinfo` 观测**：因 Avalonia `SurfaceView` 通过 `eglSwapBuffers` 直接提交 SurfaceFlinger，不经 Android HWUI，`dumpsys gfxinfo` 仅记录 5 帧框架帧，不代表真实视频 GPU 耗时。

随后完成两项优化：1）`SkiaVideoVisual` 按槽缓存 `SKImage`（每槽仅创建一次，消除逐帧创建/销毁）；2）`AndroidDirectVisual` / `VideoView.Android` 在合成线程确认新帧后通过预分配去重回调立即唤醒 UI 线程回收槽位并检查下一帧，消除 8 ms 定时器轮询尾巴。Release 全解决方案 0 警告、0 错误，NUnit `1643/1643`。重打 `M85Acceptance=true` Release ARM64 Mono AOT 安装包（SHA-256 `215A237A41768C4DFED6B958B3123065E5C18C97526C31FCCBB6D5D37827ED59`），证据保存在 `artifacts/m85-triple-opt/`：

- **144 分区条码校验**：`gridC.raw` 1018 帧全部可读（首 4、末 539、532 唯一帧号），`gridD.raw` 1093 帧中 1091 帧可读（首 2、末 539、535 唯一帧号）；两组 **`back=0, mixed=0, invalid=0, allMixed=0`**，证实按槽复用 `SKImage` 无旧帧或串帧。
- **全屏 `3008×1743` 预热 + 正式交替三轮**（全部 8/8 轮达标 ≥ 29.5 fps，D 组 4/4 轮零丢帧）：

| 轮次 | 组 | 交付 / 跳帧 | 应用交付 fps | 帧间隔 P50 / P95 / P99 (ms) | Skia 适配层分配 (B) |
| --- | --- | --- | ---: | --- | ---: |
| 预热 0 | C | 540 / 0 | 29.639 | 33.31 / 42.46 / 44.38 | 160,088 |
| 预热 0 | D | 540 / 0 | 29.628 | 33.28 / 42.55 / 50.59 | 206,728 |
| 第 1 轮 | C | 539 / 1 | 29.569 | 33.29 / 42.47 / 49.58 | 159,936 |
| 第 1 轮 | D | 540 / 0 | 29.659 | 33.32 / 42.51 / 50.04 | 209,848 |
| 第 2 轮 | C | 539 / 1 | 29.593 | 33.27 / 42.31 / 50.32 | 159,936 |
| 第 2 轮 | D | 540 / 0 | 29.553 | 33.27 / 42.61 / 50.66 | 214,528 |
| 第 3 轮 | C | 540 / 0 | 29.643 | 33.30 / 42.19 / 44.93 | 160,088 |
| 第 3 轮 | D | 540 / 0 | 29.649 | 33.30 / 42.72 / 50.66 | 215,248 |

8 轮均确认末帧 539 并排空，`maxEngineBytes=0`、整帧回读与回退均为零；`SkiaDrain` 托管分配相比优化前下降约 25%～31%（剩余 ~160 KB 为 Avalonia `ISkiaSharpApiLease` 框架层租约对象分配）。

#### 2026-12-29 收编入 `Banned.Video.Avalonia` 与真机复验

已将 `Banned.Video.Sandbox.Android` 的 `SkiaVideoVisual` 正式移入 `Banned.Video.Avalonia/Presentation/Controls/AndroidSkiaVisual.cs`，保持单 TFM `net10.0`：

- `Banned.Video.Avalonia.csproj` 新增 `<PackageReference Include="Avalonia.Skia" Version="[12.2.1,13.0.0)" />` 与 `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`（仅用于 `[LibraryImport("libEGL.so")]` 源生成，控件层无手写 `unsafe` 或指针代码）。
- 保留按槽缓存 `SKImage` 优化，去掉 `Android.Util.Log` 依赖，改为可选轻量回调 `AndroidDiagnosticCallback` 与只读快照 `AndroidSkiaDiagnostics`（`VideoView.AndroidSkiaDiagnostics`），仅在首次上下文验证与排空释放时触发。
- `VideoView.Android.cs` 直接装配 `AndroidDirectHost` + `AndroidSkiaVisual` 作为 Android EGL 共享首选路径，移除 `AndroidVisualFactory` 注入胶水，以内部开关 `UseAndroidLegacyComposition`（默认 `false`）保留独立 GLES 对照宿主 `AndroidCompositionHost`；全局开关 `EnableAndroidSharedTexture` 暂保持 `false`（待 §5 全部默认启用条件满足后再切换）。
- `Banned.Video.Sandbox.Android` 删除原 `SkiaVideoVisual.cs`，`PlaybackPage.cs` 改为配置 `UseAndroidLegacyComposition = run.Share && !run.Skia` 并订阅 `AndroidDiagnosticCallback`。
- 构建与测试：`Banned.Video.slnx` Debug 与 Release 均为 **0 警告、0 错误**（含 Trim/AOT/SingleFile 分析器与 `TreatWarningsAsErrors=true`）；Release NUnit **`1646/1646`** 通过（新增 `AndroidSkiaVisualTests` 3 项）。

同日以 Release ARM64 Mono AOT（`M85Acceptance=true`）重打独立产物（SHA-256 `0450ADEB77C68630FA341514B8F171F8490FA331F58B557D399744B4AFAD8602`，与设备 `base.apk` 一致），证据保存在 `artifacts/m85-avalonia-merge/`：

- **144 分区条码校验**（`node ..\m85-triple\grid.cjs`）：`gridC.raw` 1033 帧全部可读（首 3、末 539、530 唯一帧号），`blank=0, back=0, mixed=0, invalid=0, allMixed=0, allInvalid=0`；`gridD.raw` 1067 帧中 1065 帧可读（首 1、末 539、537 唯一帧号，启动前 2 帧空白），`back=0, mixed=0, invalid=0, allMixed=0`。
- **全屏 `3008×1743` 预热 + 正式交替三轮**（8/8 轮达标 ≥ 29.5 fps，6/8 轮零丢帧）：

| 轮次 | 组 | 交付 / 跳帧 | 应用交付 fps | 帧间隔 P50 / P95 / P99 (ms) | Skia 适配层分配 (B) |
| --- | --- | --- | ---: | --- | ---: |
| 预热 0 | C | 540 / 0 | 29.636 | 33.32 / 42.39 / 43.02 | 158,896 |
| 预热 0 | D | 540 / 0 | 29.659 | 33.28 / 42.58 / 50.00 | 208,696 |
| 第 1 轮 | C | 539 / 1 | 29.598 | 33.29 / 42.61 / 44.34 | 158,904 |
| 第 1 轮 | D | 540 / 0 | 29.656 | 33.31 / 41.87 / 50.31 | 214,816 |
| 第 2 轮 | C | 540 / 0 | 29.630 | 33.31 / 42.67 / 51.21 | 158,896 |
| 第 2 轮 | D | 540 / 0 | 29.613 | 33.30 / 42.37 / 50.61 | 213,136 |
| 第 3 轮 | C | 540 / 0 | 29.641 | 33.35 / 42.14 / 43.04 | 158,896 |
| 第 3 轮 | D | 539 / 1 | 29.576 | 33.27 / 42.51 / 50.85 | 209,624 |

- 8 轮均通过 `AndroidDiagnosticCallback` 输出 `Skia backend=OpenGL` 与 `SkiaDrain`，确认末帧 539 并排空，`maxEngineBytes=0`、整帧回读与回退均为零；`drawCpuMs` 为 C 组 `261.63～302.63 ms`、D 组 `410.15～445.48 ms`。
- **故障注入回退（`fail-D`，`--el fail 60`）**：共享 60 帧（`SkiaDrain slots=20,20,20 draws=114`）后触发 `InvalidOperationException: Injected Android composition failure`，`fallbacks=1` 安全切换为 `CpuReadback`，继续交付 347 帧回读（总 407 帧）至末帧 `539`（`confirmed=True, refs=0, queue=0/4`）并排空（`fd=218`）。

#### 2026-12-29 Windows 实机回归与独立入口包消费者核查

双屏环境探测：`\\.\DISPLAY1`（主屏）`1920×1080` @ 144 Hz / 100% 缩放 `(0,0)-(1920,1080)`；`\\.\DISPLAY2`（副屏）`2560×1600` @ 300 Hz / 150% 缩放 `(1920,0)-(4480,1600)`。所有可见窗口自检均锁定 `2560×1600` 副屏（`ShowActivated=false`），未占用主屏。证据保存在 `artifacts/m85-win-regression/`（消费者产物在 `artifacts/m7/0.1.0-m85.winreg1/`）。

- **Windows 沙盒 Debug 自检**（`--selftest ... --selftest-screen=2560x1600`，`sandbox-debug-selftest.txt`）：**`170 passed, 0 failed, 0 skipped`（`OVERALL: PASS`）**。`NVIDIA GeForce RTX 5070 Ti Laptop GPU`，`screen="(1920,0)-(4480,1600)", scale=1.5`。DXGI 共享纹理（`D3D11NtHandle` / `Win32KeyedMutex`）、兼容回读、直出、20 轮生命周期与关窗排空全部通过，`sharedNT(created/closed/failed)=456/456/0`。所有验证层检查（`ValidationLayer`、`HdrValidationLayer`、`M4_FullPipeline_ValidationLayer`、`M6_SharedValidationLayer`、`M5_HookValidationLayer`、`M7_DrainAndValidation`、`WindowClose`、`M6_SharedWindowClose`）均为 **`enabled=True, errors=0, warnings=0`**。
- **Windows 沙盒 `win-x64` NativeAOT 发布与自检**（`sandbox-aot-publish.log`、`sandbox-aot-selftest.txt`）：补齐 `vswhere.exe` 路径后发布 0 警告、0 错误（零 `ILxxxx` 警告，确认新增 `Avalonia.Skia` 与 `[LibraryImport("libEGL.so")]` 对 Windows NativeAOT 零回归）。副屏自检 **`168 passed, 0 failed, 2 skipped`（`OVERALL: PASS`）**，仅 2 项 Debug 专用验证层检查（`M6_SharedValidationLayer`、`M5_HookValidationLayer`）跳过，`sharedNT(created/closed/failed)=456/456/0`。
- **独立入口包消费者核查**（`Banned.Video.Consumer`，版本 `0.1.0-m85.winreg1`）：
  - `Pack`（4 个 `.nupkg` + 7 个内嵌 SPIR-V 校验通过）、`Portable`（35 包）、`Windows`（38 包）、`NativeAOT`（42 包）均通过 `Test-Assets.ps1`，构建日志零警告、零错误、零 `ILxxxx` 警告。
  - `project.assets.json` 确认直接依赖仅为 `Banned.Video.Avalonia`，传递依赖含 `Avalonia [12.2.1, 13.0.0)` 与 `Avalonia.Skia [12.2.1, 13.0.0)`，统一解析为 `Avalonia.Skia/12.2.1` 与 `SkiaSharp/3.119.4`，无版本冲突，RID 输出无 `.so`/`.dylib`/`shaderc`/`glslc`。
  - 无窗口 `--probe`（`Portable`、`Windows`、`NativeAOT`）均 `Probe PASS`（`16x16 yuv420p LumaChecksum=20736`）。
  - 副屏 `--selftest ... "2560x1600@1.5,1920,0"`：`Windows`（`Delivered=17 Submitted=14`）与 `NativeAOT`（`Delivered=17 Submitted=11`）均退出码 `0`、`Path=GpuShared ReadbackBytes=0`、`Drained EngineDisposed=True Attached=False`、`Composition=True FFmpeg=True`。

#### 2026-12-29 M8.5 Android 收口验收、默认启用切换与归档

所有新增测试入口（`SynthComparePage.cs` 的 `--ez synth true` 与 `PlaybackPage.cs` 的 `--el soakSec`）均严格收敛在 `Banned.Video.Sandbox.Android` 的 `#if M85_ACCEPTANCE` 内，证据目录为 `artifacts/m85-android-closeout/`。

- **`SyntheticTestBench` 完整像素对照**（APK SHA-256 `1D137F612D41A04FBE50887BC00446204573A6363BFBE0F623D0CF1F1231304B`，`synth.log`、`synth-diff.json`、`synth/*.rgba`）：6 个 `1280×720` 代表场景（`smpte_yuv420p`、`smpte_nv12`、`dark_p010`、`dark_yuv420p10le`、`pq_p010`、`pq_yuv420p10le`）均以相同渲染配置先后走 `GpuShared`（`AndroidSkiaVisual`，`ReadbackBytes=0`）和 `CpuReadback`，通过 `PixelCopy` 直接落盘原始 RGBA8 二进制文件。全部 6 场景（共 22,118,400 字节）逐像素 **`maeRgb=0, rmseRgb=0, maxDiffRgb=0, diffPixels=0, chMax=[0,0,0,0]`**。抽样核对 SMPTE 彩条/灰阶、暗场渐变与 PQ 14 阶（`0, 15, 43, 63, 98, 131, 164, 195, 219, 231, 241, 250, 254, 255`）与 Windows RTX 5070 Ti 参考一致，且上下方向正确（`flipMaeRgb` 为 `13.59～69.42`）。
- **同包 A/B/C/D ×（`1920×1080`、`3008×1743`）32 轮完整性能矩阵**（同包 `1D137F61...`，关闭像素采样，`matrix/matrix.csv`）：

| 尺寸 | 组 | 预热 0 | 第 1 轮 | 第 2 轮 | 第 3 轮 | 备注 |
| --- | --- | --- | --- | --- | --- | --- |
| 1920×1080 | A | 537 / 29.495 | 539 / 29.574 | 539 / 29.597 | 537 / 29.475 | ~4.46 GB 回读 |
| 1920×1080 | B | 539 / 29.617 | 535 / 29.366 | 538 / 29.516 | 537 / 29.410 | ~4.45 GB 回读 |
| 1920×1080 | C | 540 / 29.663 | 540 / 29.670 | 539 / 29.578 | 540 / 29.658 | 0 B 回读、0 回退 |
| 1920×1080 | D | 540 / 29.649 | 540 / 29.670 | 539 / 29.607 | 540 / 29.694 | 0 B 回读、0 回退 |
| 3008×1743 | A | 389 / 21.341 | 389 / 21.295 | 388 / 21.281 | 381 / 20.887 | ~8.10 GB 回读 |
| 3008×1743 | B | 417 / 22.845 | 422 / 23.085 | 419 / 22.977 | 420 / 23.007 | ~8.80 GB 回读 |
| 3008×1743 | C | 540 / 29.643 | 540 / 29.662 | 540 / 29.648 | 539 / 29.616 | 0 B 回读、0 回退 |
| 3008×1743 | D | 540 / 29.629 | 540 / 29.686 | 539 / 29.580 | 539 / 29.611 | 0 B 回读、0 回退 |

全部 32 轮末帧均为 `539` 且排空；全屏 C/D 全部 8 轮（含预热）均 ≥ `539/540` 帧、≥ `29.580 fps`、零回读、零回退，电池温度 `28.7～30.7°C`。

- **10 分钟持续播放稳定性**（修复长稳循环退出标志位后增量打包，SHA-256 `8DCCEA721B9BC91E3DC7573051921BC58BF80BC338552974457B90C3E3476603`，`soak/soak.log`、`soak/soak-metrics.csv`）：`group=D`, `size=ref`, `skia=true`, `--el soakSec 600`，保持同一 `VulkanRenderEngine` 与 Skia 三槽持续运行，累计 **34 轮、615.1 秒、交付 18,359 帧（第 2～34 轮全部 540/540 零跳帧）**，`BAD_STOPS=0`、`BAD_CMPS=0`、零回退。63s→602s 期间 `Graphics` 显存恒定 **`336,166 KB`**，`TOTAL PSS` `562,427→562,782 KB`，`Native Heap` `80,608→80,768 KB`，`Java Heap` `3,384→3,376 KB`，`FD` 维持 `237～240`（排空后 **`217`**），温度稳定 **`31.1°C`**；`SkiaDrain slots=6119,6120,6120 draws=31051 drawCpuMs=15173.64`。
- **默认启用切换与最终核查**：所有必验门槛均通过后，将 `VideoView.Android.cs` 中 `EnableAndroidSharedTexture` 改为默认 `true`（同步更新 `AndroidSkiaVisualTests.cs`）。全解决方案 Debug 与 Release 构建均 **0 警告、0 错误**，Release NUnit **`1646/1646`** 通过。重打最终 ARM64 APK（SHA-256 `5F425A5B23B20B41E7B1B0760B4DD3F5878CEE9DE91BC402177C560`，`default-verify/`）真机复测：
  - `default-D-ref`：`540/540` 帧、`skipped=0`、`29.662 fps`、`bytes=0`、`fallbacks=0`、`last=539`、`Drained fd=218`。
  - `default-fail-D`（`--el fail 60`）：共享 60 帧后 `fallbacks=1` 安全切换 `CpuReadback`，交付 344 帧回读（总 404 帧）至 `last=539`、`Drained fd=217`。
  - `default-A-hd`（非 EGL 默认宿主 `MainActivity`）：`540/540` 帧、`29.663 fps`、`CpuReadback`、`Drained fd=227`。

**归档与剩余补验项**：本里程碑主线必验项已全部通过并归档；受当前设备条件限制未测的仅 GLES 3.0 设备、GLES 2.0 回退与 16 KB 页设备已登记至 [PLAN.md §5](../../PLAN.md#deferred-items)。

## 7. 接口依据

- [Android NDK AHardwareBuffer](https://developer.android.com/ndk/reference/group/a-hardware-buffer)
- [Vulkan Android 外部内存](https://docs.vulkan.org/refpages/latest/refpages/source/VK_ANDROID_external_memory_android_hardware_buffer.html)
- [Vulkan 信号量 FD 导入](https://docs.vulkan.org/refpages/latest/refpages/source/VkImportSemaphoreFdInfoKHR.html)
- [EGL Android 原生栅栏](https://registry.khronos.org/EGL/extensions/ANDROID/EGL_ANDROID_native_fence_sync.txt)
