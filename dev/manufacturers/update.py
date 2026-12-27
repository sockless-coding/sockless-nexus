"""Makes src/Sockless.Nexus/Data/manufacturers.txt.gz from the public lists of the IEEE. Run it now and then:

    curl -O https://standards-oui.ieee.org/oui/oui.csv -O https://standards-oui.ieee.org/oui28/mam.csv -O https://standards-oui.ieee.org/oui36/oui36.csv
    python update.py oui.csv mam.csv oui36.csv

One line for each prefix, sorted: the hexadecimal digits, a tab, and the name."""
import csv, gzip, pathlib, sys

names = {}
for path in sys.argv[1:]:
    with open(path, encoding="utf-8", newline="") as file:
        for row in csv.DictReader(file):
            name = " ".join(row["Organization Name"].split())
            if name not in ("", "Private", "IEEE Registration Authority"):
                names[row["Assignment"].upper()] = name
if len(names) < 30000:
    sys.exit(f"Only {len(names)} prefixes: a download is not complete.")
text = "".join(f"{prefix}\t{name}\n" for prefix, name in sorted(names.items()))
target = pathlib.Path(__file__).parents[2] / "src/Sockless.Nexus/Data/manufacturers.txt.gz"
target.write_bytes(gzip.compress(text.encode("utf-8"), 9, mtime=0))
print(len(names), "prefixes,", target.stat().st_size, "bytes")
