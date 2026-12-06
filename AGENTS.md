# LECTOR 项目约定

- 在现有 LECTOR 项目内修改源码。需要更新可运行版本时，沿用 `artifacts/publish/win-x64-chat-plus` 和该目录下的 `LECTOR.exe`。
- 更新前检查 LECTOR 是否退出。运行中的实例占用发布文件时，保留当前程序，等它退出后再更新同一路径。
- 每次修改完成后，在 [CHANGELOG.md](CHANGELOG.md) 记录日期、用户可见的变更和验证结果。
- 仅在用户明确要求单独发布、归档或回退版本时，创建额外的发布目录或压缩包。
