# 归档解压验证

在 Windows 上使用 .NET 10 和 SharpCompress **0.50.12**。该发行版的 `SevenZipArchive.ExtractAllEntries()` 会在固实 7z 的同一压缩组内复用解码流。NuGet 1.0.0 对应的源码会为每个条目重新打开解码流并重放此前数据。升级依赖时应复查顺序读取与加密 fixture。[0.50.12 实现](https://github.com/adamhathcock/sharpcompress/blob/0.50.12/src/SharpCompress/Archives/SevenZip/SevenZipArchive.cs) · [1.0.0 包对应的源码](https://github.com/adamhathcock/sharpcompress/blob/b6cc95af73950c914e0c6ce7ea3511528ede1121/src/SharpCompress/Archives/SevenZip/SevenZipArchive.cs)

## 上游样本

样本位于 0.50.12 的 `tests/TestArchives/Archives`。每个加密样本分别传入正确密码、`null` 和错误密码，预期分别为解压成功、`password_required` 和 `password_invalid`。成功时应逐项比较文件内容和相对路径。[上游样本目录](https://github.com/adamhathcock/sharpcompress/tree/0.50.12/tests/TestArchives/Archives)

| 场景 | 样本 | 样本密码 |
| --- | --- | --- |
| 普通 ZIP 和数据描述符 | `Zip.deflate.zip`、`Zip.deflate.dd.zip`、`Zip.deflate.dd-.zip` | |
| ZIP 传统加密 | `Zip.deflate.pkware.zip` | `12345678` |
| WinZip AES | `Zip.deflate.WinzipAES.zip`、`Zip.deflate.WinzipAES2.zip` | `test` |
| RAR4、RAR5 普通和固实 | `Rar.rar`、`Rar.solid.rar`、`Rar5.rar`、`Rar5.solid.rar` | |
| RAR4、RAR5 内容加密与头加密 | `Rar.encrypted_filesOnly.rar`、`Rar.encrypted_filesAndHeader.rar`、`Rar5.encrypted_filesOnly.rar`、`Rar5.encrypted_filesAndHeader.rar`、`Rar5.solid.encrypted_headers.rar` | `test` |
| 7z 固实与非固实 | `7Zip.solid.1block.7z`、`7Zip.solid.Deflate.7z`、`7Zip.nonsolid.7z`、`7Zip.EmptyStream.7z` | |
| 7z 内容加密 | `7Zip.LZMA.Aes.7z`、`7Zip.LZMA2.Aes.7z` | `testpassword` |
| 7z 头加密 | 上游 `SevenZipPasswordExceptionTests.cs` 中的 Base64 样本 `EncryptedHeader`，成功时应取得内容为 `hello` 的 `data.txt` | `secret` |

ZIP 中心目录强加密、分卷归档与自解压可执行包装不在支持范围内。RAR4 和 7z 的部分加密模式无法独立校验密码，特定解码或校验失败会按 `password_invalid` 处理。异常仅携带固定错误码。[格式说明](https://github.com/adamhathcock/sharpcompress/blob/0.50.12/FORMATS.md) · [7z 头加密样本](https://github.com/adamhathcock/sharpcompress/blob/0.50.12/tests/SharpCompress.Test/SevenZip/SevenZipPasswordExceptionTests.cs)

## 本地构造样本

在 `%TEMP%` 中为每次调用准备独立空目录。ZIP 样本可用 Python 标准库 `zipfile` 构造。宿主应在失败或取消后删除这次调用的输出。

| 场景 | 样本与预期 |
| --- | --- |
| 路径 | 分别放入 `../outside.txt`、`..\outside.txt`、`/outside.txt`、`C:\outside.txt`、UNC 和设备路径、`file:stream`、`CON.txt`、`LPT¹.txt`、带尾随空格或点的路径、空段或点段。应返回 `unsafe_archive`，隔离目录外无写入。 |
| 目录和重复项 | 同名、仅大小写不同、NFC 等价、父项同时作文件和目录，均应返回 `unsafe_archive`。同一目录先由子文件隐式创建，后来出现一个同名且同大小写的显式目录项，应成功。 |
| ZIP 链接和文件系统重解析点 | 用 `ZipInfo.create_system = 3` 和 `external_attr = 0o120777 << 16` 生成 ZIP 符号链接项。将输出路径设为 NTFS junction 或其子路径。均应返回 `unsafe_archive`，实际目标目录保持空。 |
| 共享文件数 | 同一个 `ArchiveBudget` 先解压两个各含 100 个空文件的 ZIP，再解压一个含 1 个空文件的 ZIP。前两次成功，第三次返回 `limit`。 |
| 共享字节数 | 同一个 `ArchiveBudget` 先解压两个各含 100 MiB 实际数据的高压缩率 ZIP，再解压一个含 1 MiB 的 ZIP。前两次成功，第三次返回 `limit`。单个 201 MiB 样本也应返回 `limit`。 |
| 损坏及不支持 | 截断受支持的归档、改动未压缩 ZIP 文件内容以触发 CRC 校验，预期 `corrupt`。未知签名和 RAR 分卷首卷预期 `unsupported`。 |
| 取消与密码脱敏 | 预先取消时应抛出 `OperationCanceledException`。密码错误等归档异常的 `Message` 与 `Code` 相同，`InnerException` 为空。 |

每个会话的递归调用共用同一个 `ArchiveBudget`，失败前已计费的文件和字节仍计入额度。父工作流用 `ArchiveBudget.MaxDepth` 限制递归层数。同步调用会在条目与读写数据块之间检查取消令牌，父进程可在解码器或密码派生阻塞时终止 worker。父工作流应在调用成功后再递归读取输出目录。
