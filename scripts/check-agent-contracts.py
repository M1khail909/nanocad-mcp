"""Check published routes, lookup hints and alternative examples over stdio.

Run with Python and jsonschema after building the Release server. Pass an
optional path to a published executable or DLL. No CAD session is required.
"""
import argparse
import json
from pathlib import Path
import re
import subprocess
import sys
from collections import defaultdict

from jsonschema import Draft202012Validator as Validator

ROOT = Path(__file__).resolve().parents[1]
DEFAULT = ROOT / "src/NanoCAD.McpServer/bin/Release/net10.0-windows/NanoCAD.McpServer.dll"
SAMPLES = ROOT / "tests/NanoCAD.Tests/WriteAlternatives.json"
BATCH = {"create_entities": "entities", "modify_entities": "operations", "modify_structure": "operations"}


def check(condition, message):
    if not condition:
        raise ValueError(message)


def strings(node):
    if isinstance(node, dict):
        for child in node.values():
            yield from strings(child)
    elif isinstance(node, list):
        for child in node:
            yield from strings(child)
    elif isinstance(node, str):
        yield node


def request(tool, row):
    return {
        "bridge_instance_id": "11111111-1111-4111-8111-111111111111",
        "document_id": "22222222-2222-4222-8222-222222222222",
        "expected_revision": "17",
        "operation_id": "33333333-3333-4333-8333-333333333333",
        "units": "Millimeters",
        "target_space": row["space"],
        BATCH[tool]: [row["item"]],
    }


def audit(process):
    sequence = 0

    def rpc(method, params):
        nonlocal sequence
        sequence += 1
        packet = dict(jsonrpc="2.0", method=method, params=params)
        if not method.startswith("notifications/"):
            packet["id"] = sequence
        process.stdin.write(json.dumps(packet).encode() + b"\n")
        process.stdin.flush()
        if "id" not in packet:
            return
        for line in process.stdout:
            answer = json.loads(line)
            if answer.get("id") == sequence:
                check("result" in answer, answer.get("error"))
                return answer["result"]
        raise RuntimeError(f"Server ended before answering {method}")

    def guide(topic, **options):
        result = rpc("tools/call", dict(name="nanocad.get_guidance", arguments=dict(topic=topic, **options)))
        text = result["content"][0]["text"]
        check(not result.get("isError"), (options, text[:200]))
        return json.loads(text)

    init = rpc("initialize", dict(protocolVersion="2025-11-25", capabilities={},
                                 clientInfo=dict(name="agent-contracts", version="1")))
    rpc("notifications/initialized", {})
    catalog = {entry["name"].split(".")[-1]: entry["inputSchema"] for entry in rpc("tools/list", {})["tools"]}
    tools = {key for key in catalog if "point_cloud" not in key}
    lookup = re.compile(r"(?<!\w)(" + "|".join(map(re.escape, tools)) + r")(?!\w)")
    sections = {}
    paths = defaultdict(set)
    groups = defaultdict(set)
    root = guide("commands")
    for record in root["sections"]:
        section = record["section"]
        if section == "point_clouds":
            continue
        category = guide("commands", section=section)
        check(category["groups"] == record["groups"], (section, "group index mismatch"))
        for group in record["groups"]:
            groups[group].add(section)
        routes = category["routes"]
        sections[section] = {row["tool"].split(".")[-1] for row in routes}
        for route in routes:
            tool = route["tool"].split(".")[-1]
            check(tool in catalog, (section, tool, "tool not published"))
            for name in route.get("modes", route.get("variants", [])):
                paths[(tool, name)].add(section)
    check(tools - {"get_guidance"} <= set.union(*sections.values()), "Unlinked MCP tool")
    expected = {("analyze_geometry", name) for name in catalog["analyze_geometry"]["properties"]["mode"]["enum"]}
    for tool in BATCH:
        expected.update((tool, name) for name in guide("schema", operation=tool)["variants"] if "point_cloud" not in name)
    check(expected == paths.keys(), f"Mismatch between command tree and schemas {expected ^ paths.keys()}")
    check("direct3d" in paths["create_entities", "Polyline3d"], "3D polyline missing in direct3d")

    def group_routes(name, **scope):
        response = guide("commands", group=name, **scope)
        check(response["group"] == name and response["purpose"].strip(), (name, "group purpose"))
        selectors = set()
        for route in response["routes"]:
            tool = route["tool"].split(".")[-1]
            check(tool in catalog, (name, tool, "unpublished tool"))
            for selector in route.get("modes", route.get("variants", [])):
                check((tool, selector) not in selectors, (name, tool, selector, "duplicate"))
                selectors.add((tool, selector))
        check(selectors, (name, "empty group"))
        return selectors

    owners = {}
    for group, areas in groups.items():
        choices = group_routes(group)
        for key in choices:
            check(key in expected and key not in owners, (group, key, "unknown or ambiguous"))
            owners[key] = group
        check(areas == set.union(*(paths[k] for k in choices)), (group, "missing section"))
        for area in areas:
            check(group_routes(group, section=area) == {k for k in choices if area in paths[k]},
                  (group, area, "scope mismatch"))
    check(expected == owners.keys(), ("unclassified", expected - owners.keys()))
    for tool in BATCH:
        branches = guide("schema", operation=tool)
        check(set(branches["groups"]) == {group for (name, _), group in owners.items() if name == tool},
              (tool, "group membership"))

    samples = json.loads(SAMPLES.read_bytes())
    count = 0
    for (tool, variant), areas in sorted(paths.items()):
        key = f"{tool}/{variant}"
        args = dict(operation=tool, variant=variant)
        focused = guide("schema", **args, include_envelope=False)
        item = focused.get("item_schema", focused)
        reads = set(focused.get("next_reads", {}))
        reads.update(name for text in strings(item) for name in lookup.findall(text))
        reads -= {tool, "get_guidance"}
        for area in areas:
            check(reads <= sections[area], (key, area, "missing routes", reads - sections[area]))
        if tool not in BATCH or "oneOf" not in item:
            continue
        rows = samples.pop(key)
        forms = [Validator(shape) for shape in item["oneOf"]]
        check(len(rows) == len(forms), (key, "alternative count changed"))
        full = Validator(guide("schema", **args))
        compact = Validator(catalog[tool])
        for index, row in enumerate(rows):
            matches = [i for i, form in enumerate(forms) if form.is_valid(row["item"])]
            check(matches == [index], (key, index, "matching alternatives", matches))
            Validator(item).validate(row["item"])
            full.validate(request(tool, row))
            compact.validate(request(tool, row))
            count += 1
    check(not samples, ("obsolete alternatives", sorted(samples)))
    print(f"{init['serverInfo']['version']} passed {len(paths)} routes in {len(groups)} groups and {count} write alternatives")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("server", type=Path, nargs="?", default=DEFAULT)
    server = parser.parse_args().server.resolve(strict=True)
    local_dotnet = ROOT / ".tools/dotnet/dotnet.exe"
    command = [server]
    if server.suffix.lower() == ".dll":
        command.insert(0, local_dotnet if local_dotnet.exists() else "dotnet")
    with subprocess.Popen(command, cwd=ROOT, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as child:
        try:
            audit(child)
        finally:
            child.stdin.close()
            child.wait(timeout=15)
        sys.exit(child.returncode)
