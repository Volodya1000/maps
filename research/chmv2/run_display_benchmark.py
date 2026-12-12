"""Build the research driver without adding a runtime dependency to the app."""

import argparse
import subprocess
from pathlib import Path


def run(package, output, country):
    root = Path(__file__).resolve().parents[2]
    folder = root / "artifacts/forest-benchmark-driver"
    folder.mkdir(parents=True, exist_ok=True)
    references = "\n".join(
        f'<ProjectReference Include="{root}/src/CableRoutePlanner.{name}/CableRoutePlanner.{name}.csproj" />'
        for name in ("UI", "Persistence", "Infrastructure")
    )
    project = folder / "ForestDisplayBenchmark.csproj"
    project.write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>'
        "</PropertyGroup><ItemGroup>"
        f'{references}<Compile Include="{root}/research/chmv2/display_benchmark.cs" />'
        "</ItemGroup></Project>"
    )
    subprocess.run(
        [
            "dotnet",
            "run",
            "--project",
            str(project),
            "-c",
            "Release",
            "--",
            str(package.resolve()),
            str(output.resolve()),
            *(["--country"] if country else []),
        ],
        check=True,
    )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--country", action="store_true")
    args = parser.parse_args()
    run(args.package, args.output, args.country)
