"""
Builds bin/DualNetworking.dll without a .NET SDK, using the Roslyn and Mono.Cecil
assemblies that ship with Barotrauma.

Requirements: Python 3 with `pythonnet` (pip install pythonnet) and the .NET 8 runtime.

Usage: python tools/build.py [path to Barotrauma]   (default: two folders above the mod,
       i.e. the mod is expected in <Barotrauma>/LocalMods/DualNetworking)

The game's networking classes are internal, so the script first makes "publicized" copies of
DedicatedServer.dll and BarotraumaCore.dll (every member public) to compile against. At runtime
the plugin reaches them through IgnoresAccessChecksTo, declared in the source.
"""
import glob
import json
import os
import sys
import tempfile

MOD_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
GAME_DIR = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else os.path.join(MOD_DIR, "..", ".."))
SOURCES = sorted(glob.glob(os.path.join(MOD_DIR, "src", "*.cs")))
OUTPUT = os.path.join(MOD_DIR, "bin", "DualNetworking.dll")
PUBLICIZE = ["DedicatedServer.dll", "BarotraumaCore.dll"]
# Client-only assembly, would clash with DedicatedServer.dll
EXCLUDE = {"barotrauma.dll"}


def find_runtime_dir():
    base = os.path.join(os.environ.get("ProgramFiles", r"C:\Program Files"), "dotnet", "shared", "Microsoft.NETCore.App")
    versions = sorted((d for d in os.listdir(base) if d.startswith("8.")), key=lambda v: [int(x) for x in v.split(".")])
    if not versions:
        sys.exit(".NET 8 runtime not found")
    return os.path.join(base, versions[-1])


work_dir = tempfile.mkdtemp(prefix="dualnetworking_build_")
runtime_config = os.path.join(work_dir, "build.runtimeconfig.json")
with open(runtime_config, "w") as f:
    json.dump({"runtimeOptions": {"tfm": "net8.0", "framework": {"name": "Microsoft.NETCore.App", "version": "8.0.0"}}}, f)

from pythonnet import set_runtime
from clr_loader import get_coreclr

set_runtime(get_coreclr(runtime_config=runtime_config))

import clr  # noqa: E402

clr.AddReference(os.path.join(GAME_DIR, "Mono.Cecil.dll"))
clr.AddReference(os.path.join(GAME_DIR, "Microsoft.CodeAnalysis.dll"))
clr.AddReference(os.path.join(GAME_DIR, "Microsoft.CodeAnalysis.CSharp.dll"))

from System.Collections.Generic import List  # noqa: E402
from System.IO import File, MemoryStream  # noqa: E402
from System.Reflection.PortableExecutable import PEReader  # noqa: E402
from Mono.Cecil import (AssemblyDefinition, DefaultAssemblyResolver, FieldAttributes,  # noqa: E402
                        MethodAttributes, ReaderParameters, TypeAttributes)
from Microsoft.CodeAnalysis import MetadataReference, OutputKind, OptimizationLevel, SyntaxTree  # noqa: E402
from Microsoft.CodeAnalysis.CSharp import (CSharpCompilation, CSharpCompilationOptions,  # noqa: E402
                                           CSharpParseOptions, CSharpSyntaxTree, LanguageVersion)


def publicize(src, dst):
    resolver = DefaultAssemblyResolver()
    resolver.AddSearchDirectory(GAME_DIR)
    params = ReaderParameters()
    params.AssemblyResolver = resolver
    asm = AssemblyDefinition.ReadAssembly(src, params)

    def is_generated(member):
        return "<" in member.Name or any(a.AttributeType.Name == "CompilerGeneratedAttribute" for a in member.CustomAttributes)

    def visit(t):
        vis = TypeAttributes.NestedPublic if t.IsNested else TypeAttributes.Public
        t.Attributes = (t.Attributes & ~TypeAttributes.VisibilityMask) | vis
        for m in t.Methods:
            m.Attributes = (m.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public
        for fld in t.Fields:
            # Event/property backing fields would clash with the members of the same name
            if not is_generated(fld) and not any(e.Name == fld.Name for e in t.Events):
                fld.Attributes = (fld.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Public
        for n in t.NestedTypes:
            visit(n)

    for t in asm.MainModule.Types:
        visit(t)
    asm.Write(dst)
    asm.Dispose()


def is_managed(path):
    with File.OpenRead(path) as stream:
        with PEReader(stream) as pe:
            return pe.HasMetadata


refs = {}
for path in glob.glob(os.path.join(find_runtime_dir(), "*.dll")) + glob.glob(os.path.join(GAME_DIR, "*.dll")):
    name = os.path.basename(path).lower()
    if name not in refs and name not in EXCLUDE and is_managed(path):
        refs[name] = path
for name in PUBLICIZE:
    dst = os.path.join(work_dir, name)
    publicize(os.path.join(GAME_DIR, name), dst)
    refs[name.lower()] = dst

references = List[MetadataReference]()
for path in refs.values():
    references.Add(MetadataReference.CreateFromFile(path))

parse_options = CSharpParseOptions(LanguageVersion.Latest)
trees = List[SyntaxTree]()
for src in SOURCES:
    with open(src, encoding="utf-8") as f:
        trees.Add(CSharpSyntaxTree.ParseText(f.read(), parse_options, src))

options = CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithOptimizationLevel(OptimizationLevel.Release)
compilation = CSharpCompilation.Create("DualNetworking", trees, references, options)

stream = MemoryStream()
result = compilation.Emit(stream)
for d in result.Diagnostics:
    if str(d.Severity) in ("Error", "Warning") and str(d.Id) not in ("CS1701", "CS1702"):
        print(d.ToString())
if not result.Success:
    sys.exit("Build failed")

os.makedirs(os.path.dirname(OUTPUT), exist_ok=True)
with open(OUTPUT, "wb") as f:
    f.write(bytes(stream.ToArray()))
print(f"Built {OUTPUT}")
