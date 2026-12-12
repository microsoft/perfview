#!/usr/bin/env python3
"""Validate built NuGet assets and dependency groups after the solution build."""

import argparse
from pathlib import Path
import xml.etree.ElementTree as ET
from zipfile import ZipFile

TFMS = ("netstandard2.0", "netstandard2.1", "net8.0")
GROUPS = (".NETStandard2.0", ".NETStandard2.1", "net8.0")
TRACE_ID = "Microsoft.Diagnostics.Tracing.TraceEvent"
AUTH_ID = TRACE_ID + ".SymbolsAuthentication"


def package(directory, package_id):
    matches = list(Path(directory).glob(package_id + ".*.nupkg"))
    # The authentication package shares the TraceEvent package's filename prefix.
    matches = [p for p in matches if not p.name.startswith(AUTH_ID + ".") or package_id == AUTH_ID]
    if len(matches) != 1:
        raise ValueError(f"Expected one {package_id} package in {directory}, found {matches}")
    return matches[0]


def verify(path, package_id, assemblies, required_dependencies):
    # SymbolPackageFormat=snupkg places PDBs in the sibling symbol package, not the .nupkg.
    symbol_path = path.with_suffix(".snupkg")
    with ZipFile(symbol_path) as symbols:
        symbol_names = set(symbols.namelist())
    with ZipFile(path) as archive:
        names = set(archive.namelist())
        for tfm in TFMS:
            for assembly in assemblies:
                name = f"lib/{tfm}/{assembly}.dll"
                if name not in names:
                    raise ValueError(f"{path}: missing {name}")
                symbol_name = f"lib/{tfm}/{assembly}.pdb"
                if symbol_name not in symbol_names:
                    raise ValueError(f"{symbol_path}: missing {symbol_name}")
        root = ET.fromstring(archive.read(package_id + ".nuspec"))
        groups = {}
        for element in root.iter():
            if element.tag.rsplit("}", 1)[-1] == "group" and "targetFramework" in element.attrib:
                groups[element.attrib["targetFramework"].lower()] = {
                    dependency.attrib["id"]: dependency.attrib.get("version", "")
                    for dependency in element
                }
        for group in GROUPS:
            dependencies = groups.get(group.lower())
            if dependencies is None:
                raise ValueError(f"{path}: missing dependency group {group}")
            missing = set(required_dependencies) - dependencies.keys()
            if missing or any(not value or "$" in value for value in dependencies.values()):
                raise ValueError(f"{path}: invalid dependencies in {group}; missing {missing}")
        if package_id == TRACE_ID:
            if "Microsoft.Bcl.HashCode" not in groups[".netstandard2.0"]:
                raise ValueError(f"{path}: missing compatibility HashCode dependency")
            if any("Microsoft.Bcl.HashCode" in groups[group.lower()] for group in GROUPS[1:]):
                raise ValueError(f"{path}: unexpected HashCode polyfill on modern targets")
            for architecture in ("x86", "amd64", "arm64"):
                for filename in ("KernelTraceControl.dll", "msdia140.dll"):
                    if f"build/native/{architecture}/{filename}" not in names:
                        raise ValueError(f"{path}: missing {architecture}/{filename}")
            for filename in ("Dia2Lib.dll", "TraceReloggerLib.dll"):
                if f"lib/netstandard2.0/{filename}" not in names:
                    raise ValueError(f"{path}: missing COM support assembly {filename}")
            for directory in ("build", "buildTransitive"):
                if f"{directory}/{TRACE_ID}.props" not in names:
                    raise ValueError(f"{path}: missing {directory} support props")
    print(f"Verified {path}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace_directory")
    parser.add_argument("auth_directory")
    args = parser.parse_args()
    verify(package(args.trace_directory, TRACE_ID), TRACE_ID,
           (TRACE_ID, "Microsoft.Diagnostics.FastSerialization"),
           ("System.IO.Hashing", "Microsoft.Win32.Registry", "System.Collections.Immutable",
            "System.Reflection.Metadata", "System.Reflection.TypeExtensions",
            "System.Runtime.CompilerServices.Unsafe", "Microsoft.Diagnostics.NETCore.Client", "System.Text.Json"))
    verify(package(args.auth_directory, AUTH_ID), AUTH_ID, (AUTH_ID,),
           ("Azure.Identity", "Microsoft.IdentityModel.JsonWebTokens", "System.Text.Json"))


if __name__ == "__main__":
    main()
