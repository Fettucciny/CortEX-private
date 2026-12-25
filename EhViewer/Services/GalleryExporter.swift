import Foundation
import Compression
#if canImport(UIKit)
import UIKit
#endif
import zlib

/// ダウンロード済みギャラリーのエクスポート/インポート
///
/// nonisolated: プロジェクトの Default Actor Isolation = @MainActor 設定により
/// 暗黙的に main isolated になっていた結果、Task.detached 内でも main thread に
/// dispatch 戻され NSFileCoordinator の ZIP 生成が 59 秒 main を block していた。
/// enum 全体を nonisolated 化して importFromZip も予防的に main から切り離す。
nonisolated enum GalleryExporter {

    // MARK: - 古い .cortex の自動掃除

    /// tmp 配下の古い .cortex を削除する（起動時に呼ぶ）
    /// エクスポート→共有後は残す意味が無い大容量ファイルなので、前回以前のものは消す。
    /// import 用の tmp ファイルも (import_<UUID>) 対象に含む。
    /// `includeImports` only at launch: an import may be unpacking while an export starts.
    static func cleanupOldExportFiles(includeImports: Bool = false) {
        let tmp = FileManager.default.temporaryDirectory
        guard let items = try? FileManager.default.contentsOfDirectory(at: tmp, includingPropertiesForKeys: [.fileSizeKey]) else { return }
        var totalFreed: Int64 = 0
        var removedCount = 0
        for url in items {
            let isCortex = url.pathExtension == "cortex"
            let isImportTmp = includeImports && url.lastPathComponent.hasPrefix("import_")
            guard isCortex || isImportTmp else { continue }
            let size = (try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize) ?? 0
            if (try? FileManager.default.removeItem(at: url)) != nil {
                totalFreed += Int64(size)
                removedCount += 1
            }
        }
        if removedCount > 0 {
            LogManager.shared.log("Export", "cleanupOldExportFiles: removed \(removedCount) files, freed \(totalFreed / 1024 / 1024)MB")
        }
    }

    // MARK: - エクスポート（フォルダ→ZIP streaming→ShareSheet）

    /// ギャラリーフォルダをZIPにしてURLを返す
    ///
    /// ZIP streaming 版 (stored 方式、ZIP64 常時有効)。旧 NSFileCoordinator(.forUploading)
    /// は 500+ ページ作品で Code=512 失敗 + 59 秒 main block していたため廃止。
    /// 自前実装の利点:
    ///   - `progress` コールバックで実進捗報告可能 (ページ単位)
    ///   - chunk-wise 読み書きでメモリピークは 256KB 程度
    ///   - WebP/MP4 は既に圧縮済みなので stored (無圧縮) で速度優先
    /// 失敗時は throws、成功時は .cortex の URL を返す。
    static func exportAsZipStreaming(
        gid: Int,
        progress: ((_ completed: Int, _ total: Int) -> Void)? = nil,
        destOverride: URL? = nil
    ) throws -> URL {
        // 田中要望 2026-04-27: destOverride で NAS final path を直接指定可能。
        //   旧来の tmp 経由 → NAS copy フローは SSD ピーク使用量が staging × 2 となり
        //   大容量作品 (~10GB) で ENOSPC 発生。NAS 直接 stream で SSD 倍取り解消。
        //   nil 時は従来通り tmp に書く (Share Sheet などの export 用)。
        LogManager.shared.log("Export", "exportAsZipStreaming ENTER gid=\(gid) mainThread=\(Thread.isMainThread) directNAS=\(destOverride != nil)")
        cleanupOldExportFiles()

        let dm = DownloadManager.shared
        let galleryDir = galleryDirectory(gid: gid)

        guard FileManager.default.fileExists(atPath: galleryDir.path) else {
            throw NSError(domain: "GalleryExporter", code: 1,
                          userInfo: [NSLocalizedDescriptionKey: "Gallery folder not found (gid=\(gid))"])
        }

        // ディレクトリ再帰走査、相対パスを収集
        guard let enumerator = FileManager.default.enumerator(
            at: galleryDir,
            includingPropertiesForKeys: [.isRegularFileKey]
        ) else {
            throw NSError(domain: "GalleryExporter", code: 2,
                          userInfo: [NSLocalizedDescriptionKey: "Failed to list the gallery folder"])
        }

        var fileURLs: [URL] = []
        for case let fileURL as URL in enumerator {
            let isFile = (try? fileURL.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) ?? false
            if isFile { fileURLs.append(fileURL) }
        }
        guard !fileURLs.isEmpty else {
            throw NSError(domain: "GalleryExporter", code: 3,
                          userInfo: [NSLocalizedDescriptionKey: "The gallery has no files"])
        }

        // 出力先 .cortex
        let destURL: URL
        if let override = destOverride {
            destURL = override
        } else {
            let exportDir = FileManager.default.temporaryDirectory
            // downloads は @MainActor 状態。旧実装は背景スレッドから無保護で読んでいた
            // (暗黙 isolation の leniency)。明示化に伴い main 同期ホップで読む (A2-c 挙動修正)。
            let title = onMain { dm.downloads[gid]?.title } ?? "\(gid)"
            let safeName = title.replacingOccurrences(of: "/", with: "_").prefix(50)
            destURL = exportDir.appendingPathComponent("\(safeName).cortex")
        }
        try? FileManager.default.removeItem(at: destURL)

        let t0 = Date()
        let writer = try ZipStreamWriter(url: destURL)

        let total = fileURLs.count
        progress?(0, total)

        // iOS の /private/var/ と /var/ は同一場所を指すシンボリックリンクだが、
        // FileManager.enumerator(at:) が返す URL の .path は /private/var/... と
        // なる一方、galleryDir.path は /var/... の場合がある。単純な prefix 比較では
        // 一致せず、ZIP entry 名がフルパスになって import 側の metadata.json 検出が
        // 失敗する致命バグ。standardizedFileURL で両者を正規化してから差分を取る。
        let baseURL = galleryDir.standardizedFileURL
        let baseComponents = baseURL.pathComponents
        for (i, fileURL) in fileURLs.enumerated() {
            let stdURL = fileURL.standardizedFileURL
            let fullComponents = stdURL.pathComponents
            let relPath: String
            if fullComponents.count > baseComponents.count,
               Array(fullComponents.prefix(baseComponents.count)) == baseComponents {
                relPath = fullComponents.dropFirst(baseComponents.count).joined(separator: "/")
            } else {
                // フォールバック: ファイル名のみ（metadata.json や page_NNNN.jpg は衝突しない前提）
                LogManager.shared.log("Export", "path normalize fallback: base=\(baseURL.path) file=\(stdURL.path)")
                relPath = fileURL.lastPathComponent
            }
            try autoreleasepool {
                try writer.addFileStored(name: relPath, sourceURL: fileURL)
            }
            progress?(i + 1, total)
        }

        try writer.finish()

        let elapsedMs = Int(Date().timeIntervalSince(t0) * 1000)
        let size = (try? FileManager.default.attributesOfItem(atPath: destURL.path)[.size] as? Int) ?? 0
        LogManager.shared.log("Export",
            "exportAsZipStreaming DONE gid=\(gid) files=\(total) size=\(size / 1024 / 1024)MB elapsedMs=\(elapsedMs) → \(destURL.lastPathComponent)")
        return destURL
    }

    // MARK: - インポート（ZIP→フォルダ→DownloadManager登録）

    /// ZIPファイルからギャラリーをインポート。成功したらgidを返す
    static func importFromZip(url: URL) -> Int? {
        let accessing = url.startAccessingSecurityScopedResource()
        defer { if accessing { url.stopAccessingSecurityScopedResource() } }

        // ZIPを一時フォルダに展開
        let tempDir = FileManager.default.temporaryDirectory
            .appendingPathComponent("import_\(UUID().uuidString)", isDirectory: true)

        var success = false
        var coordError: NSError?
        let coordinator = NSFileCoordinator()
        coordinator.coordinate(readingItemAt: url, options: [], error: &coordError) { accessedURL in
            // ZIPを展開先にコピーしてから展開
            do {
                try FileManager.default.createDirectory(at: tempDir, withIntermediateDirectories: true)

                // FileHandle + streaming で展開 (4GB超えの .cortex にも対応)
                success = extractZipStreaming(from: accessedURL, to: tempDir)
            } catch {
                LogManager.shared.log("Export", "import failed: \(error)")
            }
        }

        guard success else {
            try? FileManager.default.removeItem(at: tempDir)
            return nil
        }

        // metadata.jsonを探してDownloadManagerに登録
        return registerImportedGallery(from: tempDir)
    }

    /// false for names that would be written outside the import folder ("../…")
    private static func isSafeEntryName(_ name: String) -> Bool {
        !name.isEmpty && !name.contains("\0") && !name.split(separator: "/").contains("..")
    }

    // MARK: - ZIP streaming 展開 (大容量対応、ZIP64 サポート)

    /// Unpacks every file of the zip, or returns false: a partly unpacked work must not replace a good copy.
    /// Memory stays at one chunk (256 KB) per file.
    private static func extractZipStreaming(from zipURL: URL, to destDir: URL) -> Bool {
        guard let toc = ExternalCortexZipReader.readTOC(zipPath: zipURL),
              let fh = try? FileHandle(forReadingFrom: zipURL) else {
            LogManager.shared.log("Export", "import: not a readable zip")
            return false
        }
        defer { try? fh.close() }

        var extractedCount = 0
        for (name, entry) in toc where !name.hasSuffix("/") {
            guard isSafeEntryName(name) else {
                LogManager.shared.log("Export", "skipped unsafe zip entry")
                continue
            }
            let ok: Bool = autoreleasepool {
                guard let dataStart = ExternalCortexZipReader.dataOffset(of: entry, in: fh),
                      (try? fh.seek(toOffset: dataStart)) != nil else { return false }
                let filePath = destDir.appendingPathComponent(name)
                try? FileManager.default.createDirectory(at: filePath.deletingLastPathComponent(), withIntermediateDirectories: true)
                FileManager.default.createFile(atPath: filePath.path, contents: nil)
                guard let destFH = try? FileHandle(forWritingTo: filePath) else { return false }
                defer { try? destFH.close() }
                return streamInflateEntry(
                    sourceFH: fh, destFH: destFH, compSize: entry.compressedSize,
                    uncompSize: entry.uncompressedSize, compMethod: Int(entry.method)
                )
            }
            guard ok else {
                LogManager.shared.log("Export", "import stopped: \(name) could not be unpacked")
                return false
            }
            extractedCount += 1
        }
        LogManager.shared.log("Export", "extracted \(extractedCount) files")
        return extractedCount > 0
    }

    // MARK: - Chunk-wise inflate (1エントリ分、メモリピーク抑制)

    /// 圧縮済みエントリを sourceFH から chunk 単位で読み、destFH に chunk 単位で書き込む
    /// chunk サイズ 256KB、ピーク消費はそれ × 2 程度に抑える見込み
    private static func streamInflateEntry(
        sourceFH: FileHandle,
        destFH: FileHandle,
        compSize: UInt64,
        uncompSize: UInt64,
        compMethod: Int
    ) -> Bool {
        let chunkSize = 256 * 1024

        // STORED (無圧縮) はそのままコピー
        if compMethod == 0 {
            var remaining = compSize
            while remaining > 0 {
                let readLen = Int(min(UInt64(chunkSize), remaining))
                guard let chunk = try? sourceFH.read(upToCount: readLen),
                      chunk.count == readLen else { return false }
                do { try destFH.write(contentsOf: chunk) } catch { return false }
                remaining -= UInt64(readLen)
            }
            return true
        }
        guard compMethod == 8 else { return false }

        // deflate: compression_stream で chunk-wise inflate
        let streamPtr = UnsafeMutablePointer<compression_stream>.allocate(capacity: 1)
        defer { streamPtr.deallocate() }

        var status = compression_stream_init(streamPtr, COMPRESSION_STREAM_DECODE, COMPRESSION_ZLIB)
        guard status == COMPRESSION_STATUS_OK else { return false }
        defer { compression_stream_destroy(streamPtr) }

        let outBuf = UnsafeMutablePointer<UInt8>.allocate(capacity: chunkSize)
        defer { outBuf.deallocate() }

        streamPtr.pointee.dst_ptr = outBuf
        streamPtr.pointee.dst_size = chunkSize
        streamPtr.pointee.src_size = 0

        var compRemaining = compSize
        var totalWritten: UInt64 = 0

        while true {
            // src 空なら次 chunk を読む
            if streamPtr.pointee.src_size == 0 && compRemaining > 0 {
                let readLen = Int(min(UInt64(chunkSize), compRemaining))
                guard let chunk = try? sourceFH.read(upToCount: readLen),
                      chunk.count == readLen else { return false }

                let isLast = (compRemaining - UInt64(chunk.count)) == 0
                let flags: Int32 = isLast ? Int32(COMPRESSION_STREAM_FINALIZE.rawValue) : 0

                let procResult: Bool = chunk.withUnsafeBytes { rawBuf -> Bool in
                    guard let base = rawBuf.baseAddress?.assumingMemoryBound(to: UInt8.self) else { return false }
                    streamPtr.pointee.src_ptr = base
                    streamPtr.pointee.src_size = chunk.count

                    while streamPtr.pointee.src_size > 0 || isLast {
                        status = compression_stream_process(streamPtr, flags)
                        let produced = chunkSize - streamPtr.pointee.dst_size
                        if produced > 0 {
                            let outData = Data(bytes: outBuf, count: produced)
                            do { try destFH.write(contentsOf: outData) } catch { return false }
                            totalWritten += UInt64(produced)
                            streamPtr.pointee.dst_ptr = outBuf
                            streamPtr.pointee.dst_size = chunkSize
                        }
                        if status == COMPRESSION_STATUS_END { return true }
                        if status == COMPRESSION_STATUS_ERROR { return false }
                        if status == COMPRESSION_STATUS_OK && streamPtr.pointee.src_size == 0 && !isLast {
                            break
                        }
                    }
                    return true
                }
                if !procResult { return false }
                compRemaining -= UInt64(chunk.count)
                if status == COMPRESSION_STATUS_END { break }
            } else if compRemaining == 0 {
                break
            }
        }

        return totalWritten == uncompSize
    }

    // MARK: - 展開済みフォルダ登録

    private static func registerImportedGallery(from tempDir: URL) -> Int? {
        let fm = FileManager.default

        // metadata.jsonを探す（直下 or サブフォルダ内）
        var metadataURL: URL?
        var gallerySourceDir: URL?

        let metaDirect = tempDir.appendingPathComponent("metadata.json")
        if fm.fileExists(atPath: metaDirect.path) {
            metadataURL = metaDirect
            gallerySourceDir = tempDir
        } else {
            // サブフォルダを探す
            if let contents = try? fm.contentsOfDirectory(at: tempDir, includingPropertiesForKeys: nil) {
                for item in contents {
                    var isDir: ObjCBool = false
                    if fm.fileExists(atPath: item.path, isDirectory: &isDir), isDir.boolValue {
                        let subMeta = item.appendingPathComponent("metadata.json")
                        if fm.fileExists(atPath: subMeta.path) {
                            metadataURL = subMeta
                            gallerySourceDir = item
                            break
                        }
                    }
                }
            }
        }

        guard let metaURL = metadataURL,
              let sourceDir = gallerySourceDir,
              let metaData = try? Data(contentsOf: metaURL),
              let meta = try? JSONDecoder().decode(DownloadedGallery.self, from: metaData) else {
            LogManager.shared.log("Export", "import: no valid metadata.json found")
            try? fm.removeItem(at: tempDir)
            return nil
        }

        guard onMain({ !DownloadManager.shared.isDownloading(gid: meta.gid) }) else {
            LogManager.shared.log("Export", "import: gid=\(meta.gid) is downloading")
            try? fm.removeItem(at: tempDir)
            return nil
        }

        // Bring the new copy next to the old one first, then swap: the old one stays until the new one is whole.
        let destDir = galleryDirectory(gid: meta.gid)
        let newDir = destDir.deletingLastPathComponent().appendingPathComponent("\(meta.gid).importing", isDirectory: true)
        do {
            try fm.createDirectory(at: destDir.deletingLastPathComponent(), withIntermediateDirectories: true)
            try? fm.removeItem(at: newDir)
            try fm.moveItem(at: sourceDir, to: newDir)
            if fm.fileExists(atPath: destDir.path) {
                _ = try fm.replaceItemAt(destDir, withItemAt: newDir)
            } else {
                try fm.moveItem(at: newDir, to: destDir)
            }
        } catch {
            LogManager.shared.log("Export", "import: copy failed: \(error)")
            try? fm.removeItem(at: newDir)
            try? fm.removeItem(at: tempDir)
            return nil
        }

        // DownloadManagerに登録
        // @Published を背景スレッドから直接 mutate していた旧実装の data race を
        // main 同期ホップで解消 (A2-c 挙動修正。登録完了後に return する順序は維持)。
        onMain {
            let dm = DownloadManager.shared
            dm.clearRecentlyDeleted(gid: meta.gid)
            dm.downloads[meta.gid] = meta
            dm.lastImportedGid = meta.gid
        }
        try? fm.removeItem(at: tempDir)

        LogManager.shared.log("Export", "imported gid=\(meta.gid) title=\(meta.title) pages=\(meta.downloadedPages.count)")
        return meta.gid
    }

    // MARK: - ヘルパー

    private static func galleryDirectory(gid: Int) -> URL {
        // 田中要望 2026-04-26 staging fix: DL save dest 設定時の staging 経路を尊重するため、
        // DownloadManager.shared.galleryDirectory を使う (旧: Documents/EhViewer/downloads ハードコード)。
        // これで isStaging gid なら staging dir、それ以外は baseDirectory に解決される。
        // galleryDirectory は @MainActor (baseDirectory が ExternalFolderManager を参照) のため
        // main 同期ホップで解決 (A2-c。旧実装は背景スレッドから無保護で呼んでいた)。
        return onMain { DownloadManager.shared.galleryDirectory(gid: gid) }
    }

    /// DownloadManager (@MainActor) の状態を export/import (背景スレッド実行) から
    /// 読み書きする際の main 同期ホップ。export/import は Task.detached から呼ばれ、
    /// その間 main は await 中で空いているため main.sync は deadlock しない。
    /// 万一 main から呼ばれた場合は直接実行 (main.sync の自己 deadlock 回避)。
    private static func onMain<T>(_ body: @MainActor () -> T) -> T {
        if Thread.isMainThread {
            return MainActor.assumeIsolated { body() }
        }
        return DispatchQueue.main.sync { MainActor.assumeIsolated { body() } }
    }
}

// MARK: - ZipStreamWriter

/// 自前 ZIP Writer (stored 方式、ZIP64 常時有効)。
/// - stored: 既に圧縮済みの画像 (WebP/JPEG/PNG/MP4) は deflate 効果薄 + CPU 浪費、stored で速度優先
/// - ZIP64: file size/offset/entry 数のいずれが 4GB/65535 を超えても安全に動く
/// - streaming: chunk 単位 (256KB) で読み書き、メモリピーク抑制
/// - nonisolated: Task.detached で別スレッド実行する background ワーカー
///   (トップレベル型のため明示。可変状態は単一コンシューマ前提)
nonisolated final class ZipStreamWriter {
    private struct Entry {
        let name: String
        let crc32: UInt32
        let size: UInt64
        let localHeaderOffset: UInt64
    }

    private let fh: FileHandle
    private var currentOffset: UInt64 = 0
    private var entries: [Entry] = []
    private var finished = false

    init(url: URL) throws {
        FileManager.default.createFile(atPath: url.path, contents: nil)
        self.fh = try FileHandle(forWritingTo: url)
    }

    deinit {
        if !finished { try? fh.close() }
    }

    /// ファイルを stored (無圧縮) で追加。
    /// メモリピーク: 256KB chunk × 2 程度 (入出力バッファ)。
    func addFileStored(name: String, sourceURL: URL) throws {
        let localHeaderOffset = currentOffset

        // 事前スキャン: CRC32 と総サイズを計算 (ZIP の LFH は CRC が先頭要求のため)
        let srcFH = try FileHandle(forReadingFrom: sourceURL)
        defer { try? srcFH.close() }

        var crc: UInt32 = 0
        var size: UInt64 = 0
        let chunkSize = 256 * 1024

        while true {
            let chunk: Data = autoreleasepool {
                (try? srcFH.read(upToCount: chunkSize)) ?? Data()
            }
            if chunk.isEmpty { break }
            crc = chunk.withUnsafeBytes { raw -> UInt32 in
                let base = raw.bindMemory(to: UInt8.self).baseAddress
                return UInt32(crc32(uLong(crc), base, UInt32(chunk.count)))
            }
            size += UInt64(chunk.count)
        }
        try srcFH.seek(toOffset: 0)

        // Local File Header
        let nameBytes = name.data(using: .utf8) ?? Data()
        var lfh = Data(capacity: 30 + nameBytes.count + 20)
        lfh.append(contentsOf: [0x50, 0x4b, 0x03, 0x04])  // signature
        lfh.append(le: UInt16(45))    // version needed (ZIP64)
        lfh.append(le: UInt16(0))     // general purpose bit flag
        lfh.append(le: UInt16(0))     // compression method = stored
        lfh.append(le: UInt16(0))     // last mod file time
        lfh.append(le: UInt16(0))     // last mod file date
        lfh.append(le: crc)
        lfh.append(le: UInt32(0xFFFFFFFF))  // comp size (ZIP64 extra で指定)
        lfh.append(le: UInt32(0xFFFFFFFF))  // uncomp size (ZIP64 extra で指定)
        lfh.append(le: UInt16(nameBytes.count))
        lfh.append(le: UInt16(20))    // extra field length (ZIP64: tag 2 + size 2 + uncomp 8 + comp 8)
        lfh.append(nameBytes)
        // ZIP64 Extended Information Extra Field
        lfh.append(le: UInt16(0x0001))
        lfh.append(le: UInt16(16))    // size of following data
        lfh.append(le: size)           // uncomp size
        lfh.append(le: size)           // comp size (stored なので同じ)
        try fh.write(contentsOf: lfh)
        currentOffset += UInt64(lfh.count)

        // ファイル本体を chunk コピー
        while true {
            let done: Bool = try autoreleasepool {
                guard let chunk = try srcFH.read(upToCount: chunkSize), !chunk.isEmpty else {
                    return true
                }
                try fh.write(contentsOf: chunk)
                currentOffset += UInt64(chunk.count)
                return false
            }
            if done { break }
        }

        entries.append(Entry(
            name: name,
            crc32: crc,
            size: size,
            localHeaderOffset: localHeaderOffset
        ))
    }

    /// Central Directory + ZIP64 EOCD + EOCD を書き出し、ファイルを閉じる。
    func finish() throws {
        guard !finished else { return }

        let cdStart = currentOffset

        // Central Directory File Headers
        for entry in entries {
            let nameBytes = entry.name.data(using: .utf8) ?? Data()
            var cd = Data(capacity: 46 + nameBytes.count + 28)
            cd.append(contentsOf: [0x50, 0x4b, 0x01, 0x02])  // signature
            cd.append(le: UInt16(45))    // version made by
            cd.append(le: UInt16(45))    // version needed
            cd.append(le: UInt16(0))     // flags
            cd.append(le: UInt16(0))     // compression method = stored
            cd.append(le: UInt16(0))     // last mod time
            cd.append(le: UInt16(0))     // last mod date
            cd.append(le: entry.crc32)
            cd.append(le: UInt32(0xFFFFFFFF))  // comp size (ZIP64)
            cd.append(le: UInt32(0xFFFFFFFF))  // uncomp size (ZIP64)
            cd.append(le: UInt16(nameBytes.count))
            cd.append(le: UInt16(28))    // extra field length (ZIP64: uncomp 8 + comp 8 + offset 8 + tag 4)
            cd.append(le: UInt16(0))     // comment length
            cd.append(le: UInt16(0))     // disk number start
            cd.append(le: UInt16(0))     // internal file attrs
            cd.append(le: UInt32(0))     // external file attrs
            cd.append(le: UInt32(0xFFFFFFFF))  // local header offset (ZIP64)
            cd.append(nameBytes)
            // ZIP64 Extra Field
            cd.append(le: UInt16(0x0001))
            cd.append(le: UInt16(24))    // size of following data
            cd.append(le: entry.size)              // uncomp size
            cd.append(le: entry.size)              // comp size (stored なので同じ)
            cd.append(le: entry.localHeaderOffset)
            try fh.write(contentsOf: cd)
            currentOffset += UInt64(cd.count)
        }

        let cdSize = currentOffset - cdStart
        let z64EocdOffset = currentOffset

        // ZIP64 End of Central Directory Record
        var z64 = Data(capacity: 56)
        z64.append(contentsOf: [0x50, 0x4b, 0x06, 0x06])
        z64.append(le: UInt64(44))     // size of ZIP64 EOCD record - 12
        z64.append(le: UInt16(45))     // version made by
        z64.append(le: UInt16(45))     // version needed
        z64.append(le: UInt32(0))      // disk number
        z64.append(le: UInt32(0))      // disk with CD
        z64.append(le: UInt64(entries.count))  // entries on disk
        z64.append(le: UInt64(entries.count))  // total entries
        z64.append(le: cdSize)
        z64.append(le: cdStart)
        try fh.write(contentsOf: z64)
        currentOffset += UInt64(z64.count)

        // ZIP64 End of Central Directory Locator
        var loc = Data(capacity: 20)
        loc.append(contentsOf: [0x50, 0x4b, 0x06, 0x07])
        loc.append(le: UInt32(0))      // disk with ZIP64 EOCD
        loc.append(le: z64EocdOffset)
        loc.append(le: UInt32(1))      // total number of disks
        try fh.write(contentsOf: loc)
        currentOffset += UInt64(loc.count)

        // End of Central Directory Record (ZIP64 で実値は 0xFFFF... にしておく)
        var eocd = Data(capacity: 22)
        eocd.append(contentsOf: [0x50, 0x4b, 0x05, 0x06])
        eocd.append(le: UInt16(0))     // disk number
        eocd.append(le: UInt16(0))     // disk with CD
        eocd.append(le: UInt16(0xFFFF))    // entries on disk (ZIP64 で実値参照)
        eocd.append(le: UInt16(0xFFFF))    // total entries (ZIP64 で実値参照)
        eocd.append(le: UInt32(0xFFFFFFFF))  // size of CD (ZIP64)
        eocd.append(le: UInt32(0xFFFFFFFF))  // offset of CD (ZIP64)
        eocd.append(le: UInt16(0))     // comment length
        try fh.write(contentsOf: eocd)
        currentOffset += UInt64(eocd.count)

        try fh.close()
        finished = true
    }
}

// MARK: - Data little-endian append helpers (ZIP is little-endian)

/// 純関数ヘルパー → nonisolated (nonisolated な ZipStreamWriter から呼ばれる)
private nonisolated extension Data {
    mutating func append(le value: UInt16) {
        var le = value.littleEndian
        Swift.withUnsafeBytes(of: &le) { self.append(contentsOf: $0) }
    }
    mutating func append(le value: UInt32) {
        var le = value.littleEndian
        Swift.withUnsafeBytes(of: &le) { self.append(contentsOf: $0) }
    }
    mutating func append(le value: UInt64) {
        var le = value.littleEndian
        Swift.withUnsafeBytes(of: &le) { self.append(contentsOf: $0) }
    }
}
