"""Rank DM-MCP queries across locally exported usage reports."""
import argparse
import json
import os
import stat
from pathlib import Path


COUNTERS = ("calls", "errors", "cancelled", "timeouts", "empty", "partial", "more", "budget",
            "bytes", "packed", "rejected")
MAX_FILES, MAX_BYTES = 256, 16 * 1024 * 1024
MAX_COUNTER = 2**63 - 1


def linked(info):
    return stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT


def reports(directory):
    directory = directory.absolute()
    if any(linked(path.lstat()) for path in (directory, *directory.parents)):
        raise ValueError("Linked report directories are unsupported")
    files = []
    remaining = MAX_BYTES
    for path in directory.iterdir():
        if not path.match("dm-mcp-usage-*.json"):
            continue
        info = path.lstat()
        if linked(info) or not stat.S_ISREG(info.st_mode):
            raise ValueError(f"Invalid report path {path.name!r}")
        remaining -= info.st_size
        if len(files) >= MAX_FILES or remaining < 0:
            raise ValueError("Report directory exceeds 256 files or 16 MiB")
        files.append((path, info.st_size))
    for path, size in sorted(files):
        with path.open("rb") as stream:
            data = stream.read(size + 1)
        if len(data) != size:
            raise ValueError(f"Report changed while reading {path.name!r}")
        yield path.name, data


def summarize(directory, view, sort, limit):
    totals = {}
    sessions = 0
    for filename, data in reports(directory):
        try:
            report = json.loads(data)
            if type(report["schema"]) is not int or report["schema"] != 1 or report["mode"] not in ("full", "explore"):
                raise ValueError()
            if not isinstance(report[view], list):
                raise ValueError()
            for row in report[view]:
                query = row["query"]
                if not isinstance(query, str) or not query or not query.isprintable():
                    raise ValueError()
                if any(type(row[k]) is not int or not 0 <= row[k] <= MAX_COUNTER for k in (*COUNTERS, "maxBytes")):
                    raise ValueError()
                if type(row["totalMs"]) not in (float, int) or not 0 <= row["totalMs"] <= MAX_COUNTER:
                    raise ValueError()
                total = totals.setdefault(query, dict.fromkeys((*COUNTERS, "totalMs", "maxBytes"), 0))
                for key in (*COUNTERS, "totalMs"):
                    total[key] += row[key]
                total["maxBytes"] = max(total["maxBytes"], row["maxBytes"])
        except (KeyError, TypeError, ValueError, OverflowError, RecursionError):
            raise ValueError(f"Invalid or unsupported usage report {filename!r}") from None
        sessions += 1
    rows = []
    for query, total in totals.items():
        count = total["calls"]
        rows.append(dict(query=query, **total,
                         meanMs=round(total["totalMs"] / count, 3) if count else 0,
                         meanBytes=round(total["bytes"] / count, 1) if count else 0))
    field = "totalMs" if sort == "time" else sort
    rows.sort(key=lambda row: (-row[field], row["query"]))
    return dict(schema=1, sessions=sessions, view=view, sort=sort, totalQueries=len(rows), rows=rows[:limit])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", nargs="?", type=Path, default=os.getenv("DM_MCP_USAGE_DIR") or None,
                        help="Directory of reports, defaults to DM_MCP_USAGE_DIR")
    parser.add_argument("--view", choices=("calls", "steps"), default="calls",
                        help="Compare MCP calls or internal exploration steps separately")
    parser.add_argument("--sort", choices=("calls", "bytes", "errors", "time"), default="calls")
    parser.add_argument("--limit", type=int, default=20, help="Maximum number of queries to show")
    parser.add_argument("--json", action="store_true", help="Include all counters and weighted means as JSON")
    args = parser.parse_args()
    if args.directory is None or args.limit < 1:
        parser.error("Provide a directory or DM_MCP_USAGE_DIR and a positive limit")
    try:
        report = summarize(args.directory, args.view, args.sort, args.limit)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    if args.json:
        print(json.dumps(report, indent=2))
        return
    print(f"{report['sessions']} sessions, {args.view}, top {len(report['rows'])} of {report['totalQueries']} by {args.sort}")
    print("  calls  errors   empty  partial   more  budget        bytes    total ms    mean ms  query")
    for r in report["rows"]:
        print(f"{r['calls']:7} {r['errors']:7} {r['empty']:7} {r['partial']:8} {r['more']:6} {r['budget']:7} "
              f"{r['bytes']:12} {r['totalMs']:11.2f} {r['meanMs']:10.2f}  {r['query']}")


if __name__ == "__main__":
    main()
