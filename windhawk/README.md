# WinIsland 任务栏插槽模组（Windhawk）

让 WinIsland 真正"排开"任务栏原生图标/开始按钮的唯一可行手段。

## 为什么需要它

Windows 11 22H2+（含 24H2 / build 26100）的任务栏由 explorer.exe 内部的 XAML
（`Taskbar.View.dll`）自绘。`TrayNotifyWnd` / `ReBarWindow32` / `Start` 这些 legacy
子窗口只是镜像——从外部 `SetWindowPos` 移动它们，可见图标纹丝不动（已实机两次验证）。

因此"把图标排开"必须改 explorer 自己的 XAML 布局，也就是 Windhawk 那类注入模组
（TAI / Taskbar Zones / Taskbar height and icon size）干的活。本模组照 TAI 的成熟
挂钩实现：挂钩 `TaskbarController::UpdateFrameHeight`，给任务栏框架元素加一段水平
`Margin`，把开始按钮 + 应用图标整体推开，在指定边缘留出岛体专属插槽。WinIsland
现有的空闲段探测（UIA）随后会把岛嵌进那个插槽。

## 安装

1. 安装 Windhawk（免费、开源、安全注入引擎，带崩溃保护与一键禁用）：
   https://windhawk.net/
2. 打开 Windhawk → 「Create a new mod」→ 把 `winisland-taskbar-slot.wh.cpp`
   的内容整段粘进去 → 编译并启用。
   （或把本文件放进 Windhawk 的 mods 目录后在界面里启用。）
3. 设置：
   - `SlotWidth`：插槽宽度（逻辑像素 DIP），设成约等于 WinIsland 紧凑态宽度
     （例如 230–340）。
   - `SlotSide`：`left`（任务栏左对齐时用）或 `right`（托盘旁留位）。
4. WinIsland 侧：设置 → 通用 → 位置=底部、对齐=左、打开「真嵌入任务栏」。
   岛会自动嵌进模组留出的插槽。

## 安全与兼容

- 所有指针访问都有守卫：若本机构建解析不出内部偏移，模组保持 inactive，不碰内存。
- 布局异常被 try/catch 吞掉，不会穿进 explorer。
- 卸载/禁用模组即恢复原任务栏（`Wh_ModUninit` 清除插槽意图）。
- 版本敏感：偏移读取基于 build 26100 的字节模式；Windows 大更新后若失效，
  模组会自动 inactive（不会崩溃），需按新版 TAI 更新偏移。

## 状态

机制与挂钩符号取自 DarkionAvey 的 TAI 模组及 "Taskbar height and icon size"
模组（均为公开 Windhawk 模组）。本模组尚需在装有 Windhawk 的实机上编译验证
Margin 推开效果与岛体嵌位。