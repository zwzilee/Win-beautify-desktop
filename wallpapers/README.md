# 壁纸库

本目录存放官方内置壁纸，配合 `wallpapers.json` 清单分发给客户端。

## 上传规范

- 文件名：英文/数字/连字符，不要中文和空格（例：`w001.jpg`、`sunset-mountain.jpg`）
- 格式：JPG（质量 85 左右）；PNG/WebP 不支持为系统壁纸，勿传
- 尺寸：最长边 ≤ 3840px
- 单张体积：≤ 5MB（GitHub 单文件 100MB 硬上限，仓库总量建议 < 1GB）

## 直链规则

```
https://raw.githubusercontent.com/llm147369/GlassBoard-Source/main/wallpapers/文件名.jpg
```

国内客户端走 ghfast.top / gh-proxy.com / ghproxy.net 镜像回退（复用 OnlineUpdate 逻辑）。

## 清单

根目录 `wallpapers.json`：每张壁纸一条记录（文件名、名称、大小、URL）。图多后可加 GitHub Actions 自动生成。
