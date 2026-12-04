import base64
import json
import re
import subprocess
from dataclasses import dataclass, replace
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unicodedata import east_asian_width


REPO = "GitRuozhi/TileWall"
LEDGER = "docs/GitHubReleaseAssets.md"
KEEP = 5
PROTECTED_RELEASES = json.loads(
    (Path(__file__).resolve().parents[1] / "release-retention.json").read_text(encoding="utf-8")
)
BEIJING = timezone(timedelta(hours=8))
HEADINGS = ("标签", "冻结提交", "发布日期", "文件名", "SHA-256", "累计下载量", "文件大小（字节）", "状态")
PENDING = "待清理"
DELETED = "已删除"


@dataclass(frozen=True)
class Record:
    tag: str
    source: str
    date: str
    name: str
    digest: str
    downloads: int
    size: int
    status: str

    def key(self):
        return self.tag, self.name, self.digest

    def cells(self):
        return (
            self.tag, f"`{self.source}`", self.date, f"`{self.name}`", f"`{self.digest}`",
            str(self.downloads), f"{self.size:,}", self.status,
        )


def api(path, *args, payload=None):
    result = subprocess.run(
        ["gh", "api", f"repos/{REPO}/{path}", *args],
        input=json.dumps(payload) if payload is not None else None,
        stdout=subprocess.PIPE,
        encoding="utf-8",
        check=True,
    )
    return json.loads(result.stdout) if result.stdout.strip() else None


def list_api(path):
    return [item for page in api(f"{path}?per_page=100", "--paginate", "--slurp") for item in page]


def release_version(tag):
    if re.fullmatch(r"V\d+\.\d{2,}", tag):
        return tuple(map(int, tag[1:].split(".")))
    return (0, 0)


def formal_releases():
    releases = [release for release in list_api("releases")
                if not release["draft"] and not release["prerelease"] and release["published_at"]
                and release_version(release["tag_name"]) >= (1, 55)]
    return sorted(releases, key=lambda release: (release["published_at"], release_version(release["tag_name"])),
                  reverse=True)


def release_assets(release_id):
    return list_api(f"releases/{release_id}/assets")


def eligible_release_ids(releases):
    return {release["id"] for release in releases[KEEP:]
            if release["tag_name"] not in PROTECTED_RELEASES}


def day_in_beijing(timestamp):
    return datetime.fromisoformat(timestamp).astimezone(BEIJING).date().isoformat()


def read_records(ledger):
    table = [line for line in ledger.splitlines() if line.startswith("|")]
    cells = [tuple(cell.strip() for cell in line.split("|")[1:-1]) for line in table]
    if not cells or cells[0] != HEADINGS:
        raise ValueError("Unexpected attachment ledger headings")
    records = {}
    for tag, source, day, name, digest, count, size, status in cells[2:]:
        record = Record(tag, source.strip("`"), day, name.strip("`"), digest.strip("`"),
                        int(count), int(size.replace(",", "")), status)
        if status not in ("", PENDING, DELETED) or record.key() in records:
            raise ValueError(f"Invalid ledger entry for {tag} {name}")
        records[record.key()] = record
    return records


def frozen_source(tag):
    subject = api(f"commits/{tag}")["commit"]["message"].partition("\n")[0]
    match = re.match(r"^sync: source ([0-9a-f]{40})(?: |$)", subject)
    if not match:
        raise ValueError(f"Cannot identify the build source for {tag}")
    return match.group(1)


def asset_key(tag, asset):
    digest = asset.get("digest") or ""
    name = asset["name"]
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest) or any(c in name for c in "|`\r\n"):
        raise ValueError(f"Cannot record checksum or filename for {tag} {name!r}")
    return tag, name, digest.removeprefix("sha256:")


def collect_records(releases, records):
    sources = {record.tag: record.source for record in records.values()}
    pending = []
    eligible = eligible_release_ids(releases)
    for release in releases:
        tag = release["tag_name"]
        release_id = release["id"]
        date = day_in_beijing(release["published_at"])
        assets = release_assets(release_id)
        if assets and tag not in sources:
            sources[tag] = frozen_source(tag)

        current = set()
        for asset in assets:
            if asset["state"] != "uploaded":
                raise ValueError(f"Attachment upload incomplete for {tag} {asset['name']}")
            key = asset_key(tag, asset)
            current.add(key)
            records[key] = Record(tag, sources[tag], date, key[1], key[2],
                                  asset["download_count"], asset["size"], "")
            if release_id in eligible:
                pending.append((release_id, asset["id"], key))

        for key, record in records.items():
            if record.tag == tag and key not in current and record.status != DELETED:
                records[key] = replace(record, status=DELETED)
    return pending


def display_width(cell):
    return sum(2 if east_asian_width(char) in ("F", "W") else 1 for char in cell)


def render_ledger(records, published, today):
    ordered = sorted(records.values(), key=lambda row: (row.name, row.digest))
    ordered.sort(key=lambda row: (published.get(row.tag, row.date), release_version(row.tag)), reverse=True)
    rows = [HEADINGS, *(row.cells() for row in ordered)]
    widths = [max(map(display_width, column)) for column in zip(*rows)]
    right_aligned = (5, 6)

    def format_row(row):
        padded = []
        for index, (cell, width) in enumerate(zip(row, widths)):
            padding = " " * (width - display_width(cell))
            padded.append(padding + cell if index in right_aligned else cell + padding)
        return "| " + " | ".join(padded) + " |"

    divider = tuple("-" * (width - 1) + ":" if index in right_aligned else "-" * width
                    for index, width in enumerate(widths))
    lines = ["# GitHub 附件台账", "", f"发布日期为北京时间。下载量截至 {today}。", "",
             format_row(HEADINGS), format_row(divider), *(format_row(row) for row in rows[1:])]
    return "\n".join(lines) + "\n"


def save_ledger(previous, new):
    text, sha = previous
    if text == new:
        return previous
    saved = api(f"contents/{LEDGER}", "--method", "PUT", "--input", "-", payload={
        "branch": "main",
        "message": "Update release attachment ledger",
        "sha": sha,
        "content": base64.b64encode(new.encode("utf-8")).decode("ascii"),
    })
    return new, saved["content"]["sha"]


def main():
    releases = formal_releases()
    published = {release["tag_name"]: release["published_at"] for release in releases}
    today = datetime.now(BEIJING).date().isoformat()

    file = api(f"contents/{LEDGER}?ref=main")
    original = base64.b64decode(file["content"]).decode("utf-8"), file["sha"]
    recorded = read_records(original[0])
    records = recorded.copy()
    pending = collect_records(releases, records)

    if not pending:
        save_ledger(original, render_ledger(records, published, today))
        print("Ledger updated. No attachments to remove.")
        return

    snapshot = original
    if any(recorded.get(key) != records[key] for _, _, key in pending):
        snapshot = save_ledger(original, render_ledger(records, published, today))

    affected = {release_id: key[0] for release_id, _, key in pending}
    eligible = eligible_release_ids(formal_releases())
    if not eligible.issuperset(affected):
        raise RuntimeError("Release eligibility changed during the run. Rerun to refresh the cleanup list.")
    try:
        for _, asset_id, _ in pending:
            api(f"releases/assets/{asset_id}", "--method", "DELETE")
    finally:
        remaining = {asset_key(tag, asset) for release_id, tag in affected.items()
                     for asset in release_assets(release_id)}
        for _, _, key in pending:
            if key not in remaining:
                records[key] = replace(records[key], status=DELETED)
        save_ledger(snapshot, render_ledger(records, published, today))

    if any(key in remaining for _, _, key in pending):
        raise RuntimeError("Some planned attachments still exist")
    print(f"Verified removal of {len(pending)} attachments and updated the ledger.")


if __name__ == "__main__":
    main()
