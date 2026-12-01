# ReactionSpeedLab · 低误差本地反应速度测试软件

基于 .NET Framework + Win32 原生 API / Direct3D 11 DXGI Flip-Model 打造的独立 Windows 桌面应用（单文件 `ReactionSpeedLab.exe`，约 101 KB，零外部依赖、零联网、不安装后台驱动、不注入游戏进程）。

## 快速下载（Windows x64）

前往 [Releases 页面](https://github.com/Sensrey/ReactionSpeedLab/releases) 直接下载单文件 `ReactionSpeedLab.exe`（附 `ReactionSpeedLab.exe.sha256` 校验值），双击即可运行。

## 支持的 4 种测试模式

1. **鼠标按下 (Mouse Down)**：点击测试区后进入红色等待画面，变绿瞬间按下目标鼠标键（左键/右键/中键/侧键 X1/X2）。
2. **鼠标抬起 (Mouse Up)**：在测试区内按住目标鼠标键不放进入红色等待，变绿瞬间抬起手指。
3. **按键按下 (Key Down)**：按下并松开（或点击测试区）进入红色等待，变绿瞬间按下指定的键盘按键。
4. **按键抬起 (Key Up)**：按住指定键盘按键不放进入红色等待，变绿瞬间抬起手指（自动过滤系统连发信号）。

## 精度与防串扰设计

- **原始 QPC 严谨判定**：所有轮次保留原始 `DrawDoneQpc`、`PresentQpc` 与 `InputQpc`；早于起算时刻的输入直接判定为抢跑或无效，绝不截断成 `0 ms` 计入成绩；缺失呈帧时间时明确标记为“不可用”，绝不拿绘制时间替代。
- **按模式与目标独立统计**：保留完整实验记录的同时，按 `(模式, 目标按键, 计时基准)` 独立计算轮数进度、中位数、均值、极值、标准差与抢跑次数，支持直接横向对比按下与抬起成绩。
- **DXGI Flip-Model 统一渲染与呈帧核对**：通过 `DXGI_SWAP_EFFECT_FLIP_DISCARD` 独占呈现测试区红绿切换，使用 `GetLastPresentCount` 绑定绿色帧编号并通过 `GetFrameStatistics` 读取硬件 `SyncQPCTime`；若不支持 DXGI 才回退到 GDI，并在基准名称中如实标明“桌面合成时间估计 (DWM)”。
- **独立高优先级 Raw Input 线程**：使用专用的 `ThreadPriority.Highest` 消息窗口线程接收 `WM_INPUT` 并在第一行抓取 QPC 时间戳，避免主界面重绘或统计排序队列阻塞输入采样。

## 编译与自检

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
.\ReactionSpeedLab.exe --self-test
```
