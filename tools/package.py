#!/usr/bin/env python3
# -*- coding:utf-8 -*-

import os
import pathlib
from typing import Callable
import common
import zipfile


def main():
    root_dir = common.root_dir()
    config = common.load_config()

    files = common.collect_files(common.mod_dir())

    archive_dir = root_dir / "archives"
    rel_mod_dir = common.mod_dir().relative_to(root_dir)

    os.makedirs(archive_dir, exist_ok=True)

    def archive(
        suffix: str,
        valid: Callable[[pathlib.Path], bool] = lambda _: True,
        include_docs: bool = True,
    ) -> None:
        with zipfile.ZipFile(
            archive_dir / f"{common.PLUGIN_NAME}{suffix}_{config['version']}.zip",
            "w",
            zipfile.ZIP_DEFLATED,
        ) as zip:
            for file in files:
                if valid(file):
                    # The compiler archive is already compressed, deflate would only slow it down.
                    compress_type = (
                        zipfile.ZIP_STORED if file.suffix == ".zst" else None
                    )
                    zip.write(
                        file, file.relative_to(root_dir), compress_type=compress_type
                    )
            if include_docs:
                zip.write(root_dir / "ReadMe.md", rel_mod_dir / "ReadMe.md")
                zip.write(root_dir / "LICENSE", rel_mod_dir / "LICENSE")

    def is_compiler(file: pathlib.Path) -> bool:
        return file.name.startswith("com.unity.burst@")

    archive("", lambda file: not is_compiler(file) and file.suffix != ".pdb")
    archive("_Compiler", is_compiler, include_docs=False)


if __name__ == "__main__":
    main()
