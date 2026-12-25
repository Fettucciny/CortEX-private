// Tests for the code a mistake hurts most: page reading, zip files and "is this download complete".
// Run on every build before the app is compiled (.github/workflows/build-unsigned-ipa.yml):
//   swiftc -swift-version 5 -default-isolation MainActor tests/main.swift <the app files listed there>
import Foundation

// stand-ins for the two app types these files use
nonisolated final class LogManager: Sendable {
    static let shared = LogManager()
    func log(_ category: String, _ message: String) {}
}
nonisolated enum SecurityScopedBookmark {
    static func access(_ bookmark: Data, _ body: (URL) throws -> Void) throws {}
}

var failed = 0
func check(_ ok: Bool, _ name: String) {
    if !ok { failed += 1 }
    print(ok ? "PASS" : "FAIL", name)
}

// MARK: - Is this download complete?

check(DownloadedGallery.countsAsComplete(done: 200, expected: 200, stoppedEarly: true), "all pages = complete")
check(!DownloadedGallery.countsAsComplete(done: 60, expected: 200, stoppedEarly: true), "stopped by the image limit = not complete")
check(DownloadedGallery.countsAsComplete(done: 199, expected: 200, stoppedEarly: false), "a page the server can't deliver doesn't hold it back")
check(!DownloadedGallery.countsAsComplete(done: 0, expected: 200, stoppedEarly: false), "no pages = not complete")
check(!DownloadedGallery.countsAsComplete(done: 0, expected: 0, stoppedEarly: false), "unknown page count = not complete")

// MARK: - Zip files

/// A zip with one stored file, "page_0000.jpg" holding "hello". `cdSize` / `dataSize` overwrite what the zip claims.
func makeZip(cdSize: Int? = nil, dataSize: Int? = nil) -> Data {
    var zip = Data()
    func put(_ value: Int, _ bytes: Int) { for i in 0..<bytes { zip.append(UInt8((value >> (i * 8)) & 0xFF)) } }
    let name = Data("page_0000.jpg".utf8), body = Data("hello".utf8)
    put(0x04034b50, 4); put(20, 2); put(0, 2); put(0, 2); put(0, 4); put(0, 4)
    put(body.count, 4); put(body.count, 4); put(name.count, 2); put(0, 2)
    zip.append(name); zip.append(body)
    let cdStart = zip.count
    put(0x02014b50, 4); put(20, 2); put(20, 2); put(0, 2); put(0, 2); put(0, 4); put(0, 4)
    put(dataSize ?? body.count, 4); put(body.count, 4); put(name.count, 2); put(0, 2); put(0, 2)
    put(0, 2); put(0, 2); put(0, 4); put(0, 4)
    zip.append(name)
    let realSize = zip.count - cdStart
    put(0x06054b50, 4); put(0, 2); put(0, 2); put(1, 2); put(1, 2)
    put(cdSize ?? realSize, 4); put(cdStart, 4); put(0, 2)
    return zip
}

let zipURL = FileManager.default.temporaryDirectory.appendingPathComponent("cortex-test-\(UUID().uuidString).zip")
func readZip(_ data: Data) -> [String: ZipEntry]? {
    try? data.write(to: zipURL)
    return ExternalCortexZipReader.readTOC(zipPath: zipURL)
}

let good = readZip(makeZip())
check(good?.count == 1, "zip: one file listed")
if let entry = good?["page_0000.jpg"] {
    check(ExternalCortexZipReader.extractEntry(zipPath: zipURL, entry: entry) == Data("hello".utf8), "zip: file reads back")
}
check(readZip(makeZip(cdSize: 0x7FFFFFFF)) == nil, "zip: list longer than the file is refused")
check(readZip(makeZip(dataSize: 0x7FFFFFFF)) == nil, "zip: page longer than the file is refused")
check(readZip(makeZip(cdSize: 30)) == nil, "zip: cut-off list is refused")
// a size of 0xFFFFFFFF points to an extra field that isn't there: used to read past the end
check(readZip(makeZip(dataSize: 0xFFFFFFFF)) == nil, "zip: missing 64-bit sizes are refused")
check(readZip(Data("not a zip".utf8)) == nil, "zip: other files are refused")
try? FileManager.default.removeItem(at: zipURL)

// MARK: - Page reading

// 1. ギャラリーURL抽出
let galleryHTML = """
<tr><td><a href="https://exhentai.org/g/12345/abc123def/">
<div class="glink">Test Gallery Title</div>
</a></td></tr>
"""
let galleries = HTMLParser.parseGalleryList(html: galleryHTML)
check(galleries.count == 1, "parseGalleryList: count")
check(galleries.first?.gid == 12345, "parseGalleryList: gid")
check(galleries.first?.token == "abc123def", "parseGalleryList: token")
check(galleries.first?.title == "Test Gallery Title", "parseGalleryList: title")

// 2. 空HTMLでクラッシュしない
let emptyGalleries = HTMLParser.parseGalleryList(html: "")
check(emptyGalleries.isEmpty, "parseGalleryList: empty")

// 3. ページ番号パース
let pageHTML = """
<table class="ptt"><tr>
<td class="ptds"><a>3</a></td>
<td><a href="?page=4">4</a></td>
<td><a href="?page=5">5</a></td>
</tr></table>
"""
let pageNum = HTMLParser.parsePageNumber(html: pageHTML)
check(pageNum.current == 3, "parsePageNumber: current")
check(pageNum.maximum >= 5, "parsePageNumber: maximum")

// 4. nextURL抽出
let nextHTML = """
<a id="unext" href="https://exhentai.org/favorites.php?next=12345">Next</a>
"""
let nextPage = HTMLParser.parsePageNumber(html: nextHTML)
check(nextPage.nextURL != nil, "parsePageNumber: nextURL exists")
check(nextPage.hasNext, "parsePageNumber: hasNext")

// 5. nextURLなし
let noNextHTML = "<div>no pagination</div>"
let noNext = HTMLParser.parsePageNumber(html: noNextHTML)
check(noNext.nextURL == nil, "parsePageNumber: no nextURL")

// 6. 画像ページURL抽出
let imgPageHTML = """
<div id="gdt">
<a href="https://exhentai.org/s/abc123/12345-1">thumb</a>
<a href="https://exhentai.org/s/def456/12345-2">thumb</a>
</div>
<table class="ptt"></table>
"""
let imgURLs = HTMLParser.parseImagePageURLs(html: imgPageHTML)
check(imgURLs.count == 2, "parseImagePageURLs: count")

// 7. フル画像URL抽出
let fullImgHTML = """
<img id="img" src="https://hath.network/h/abc123.jpg" />
"""
let fullURL = HTMLParser.parseFullImageURL(html: fullImgHTML)
check(fullURL != nil, "parseFullImageURL: exists")
check(fullURL?.absoluteString.contains("abc123") == true, "parseFullImageURL: content")

// 8. フル画像URLなし
let noImgHTML = "<div>no image</div>"
check(HTMLParser.parseFullImageURL(html: noImgHTML) == nil, "parseFullImageURL: nil")

// 9. HTMLエンティティデコード
let decoded = HTMLParser.decodeHTMLEntities("Hello &amp; World &lt;test&gt;")
check(decoded == "Hello & World <test>", "decodeHTMLEntities: basic")

// 10. 数値エンティティ
let numDecoded = HTMLParser.decodeHTMLEntities("&#65;&#66;&#67;")
check(numDecoded == "ABC", "decodeHTMLEntities: numeric")

// 11. 16進エンティティ
let hexDecoded = HTMLParser.decodeHTMLEntities("&#x41;&#x42;")
check(hexDecoded == "AB", "decodeHTMLEntities: hex")

// 12. レーティング抽出（正規表現）
let ratingHTML = """
<div class="ir" style="background-position:-16px -21px"></div>
"""
// -16px = 4.0, -21px = -0.5 → 3.5
if let match = HTMLParser.firstMatch(ratingHTML, pattern: #"background-position:\s*(-?\d+)px\s+(-?\d+)px"#) {
    check(match.count >= 3, "rating: match groups")
}

print(failed == 0 ? "All tests passed" : "\(failed) failed")
exit(failed == 0 ? 0 : 1)
