"""Confirms the built exe carries icon resources (RT_ICON + RT_GROUP_ICON).

An icon that only exists in XAML is invisible in Explorer and the taskbar, so this
checks the actual PE resource directory instead of trusting the build.
"""

import struct
import sys

RT_ICON = 3
RT_GROUP_ICON = 14


def read_uint(data, offset, size, signed=False):
    return int.from_bytes(data[offset:offset + size], "little", signed=signed)


def find_section(data, rva, sections):
    for (virtual_address, virtual_size, raw_size, raw_pointer) in sections:
        if virtual_address <= rva < virtual_address + max(virtual_size, raw_size):
            return raw_pointer + (rva - virtual_address)
    return None


def resource_types(path):
    with open(path, "rb") as handle:
        data = handle.read()

    if data[:2] != b"MZ":
        raise SystemExit("not a PE file")

    pe = read_uint(data, 0x3C, 4)
    if data[pe:pe + 4] != b"PE\0\0":
        raise SystemExit("missing PE signature")

    coff = pe + 4
    section_count = read_uint(data, coff + 2, 2)
    optional_size = read_uint(data, coff + 16, 2)
    optional = coff + 20

    magic = read_uint(data, optional, 2)
    directories = optional + (112 if magic == 0x20B else 96)

    resource_rva = read_uint(data, directories + 2 * 8, 4)
    if resource_rva == 0:
        raise SystemExit("no resource directory")

    section_table = optional + optional_size
    sections = []
    for index in range(section_count):
        entry = section_table + index * 40
        sections.append((
            read_uint(data, entry + 12, 4),   # virtual address
            read_uint(data, entry + 8, 4),    # virtual size
            read_uint(data, entry + 16, 4),   # raw size
            read_uint(data, entry + 20, 4),   # raw pointer
        ))

    base = find_section(data, resource_rva, sections)
    if base is None:
        raise SystemExit("resource section not mapped")

    named = read_uint(data, base + 12, 2)
    ids = read_uint(data, base + 14, 2)

    found = {}
    for index in range(named + ids):
        entry = base + 16 + index * 8
        name = read_uint(data, entry, 4)
        if name & 0x80000000:
            continue
        offset = read_uint(data, entry + 4, 4)
        found[name] = base + (offset & 0x7FFFFFFF) if offset & 0x80000000 else None

    group_dirs = []
    group_base = found.get(RT_GROUP_ICON)
    if group_base is not None:
        entries = read_uint(data, group_base + 12, 2) + read_uint(data, group_base + 14, 2)
        for index in range(entries):
            entry = group_base + 16 + index * 8
            sub = read_uint(data, entry + 4, 4)
            if not sub & 0x80000000:
                continue
            leaf_base = base + (sub & 0x7FFFFFFF)   # offsets are relative to the resource dir
            leaf_count = read_uint(data, leaf_base + 12, 2) + read_uint(data, leaf_base + 14, 2)
            leaf = leaf_base + 16 + (leaf_count - 1) * 8 if leaf_count else None
            if leaf is None:
                continue

            data_offset = read_uint(data, leaf + 4, 4)
            if data_offset & 0x80000000:
                continue

            data_entry = base + data_offset
            image_rva = read_uint(data, data_entry, 4)
            image_size = read_uint(data, data_entry + 4, 4)

            image_offset = find_section(data, image_rva, sections)
            if image_offset is None:
                continue

            count = read_uint(data, image_offset + 4, 2)
            sizes = []
            for i in range(count):
                frame = image_offset + 6 + i * 14
                widths = read_uint(data, frame, 1) or 256
                sizes.append(widths)
            group_dirs.append({"bytes": image_size, "sizes": sorted(sizes)})

    return set(found), len(found), group_dirs


def embedded_frames(path):
    """sha256 of each RT_ICON payload, to prove the exe carries the current icon file."""
    import hashlib

    with open(path, "rb") as handle:
        data = handle.read()

    pe = read_uint(data, 0x3C, 4)
    coff = pe + 4
    section_count = read_uint(data, coff + 2, 2)
    optional_size = read_uint(data, coff + 16, 2)
    optional = coff + 20
    magic = read_uint(data, optional, 2)
    directories = optional + (112 if magic == 0x20B else 96)
    resource_rva = read_uint(data, directories + 2 * 8, 4)

    section_table = optional + optional_size
    sections = []
    for index in range(section_count):
        entry = section_table + index * 40
        sections.append((read_uint(data, entry + 12, 4), read_uint(data, entry + 8, 4),
                         read_uint(data, entry + 16, 4), read_uint(data, entry + 20, 4)))

    base = find_section(data, resource_rva, sections)
    named = read_uint(data, base + 12, 2)
    ids = read_uint(data, base + 14, 2)

    icons = None
    for index in range(named + ids):
        entry = base + 16 + index * 8
        if read_uint(data, entry, 4) == RT_ICON:
            icons = base + (read_uint(data, entry + 4, 4) & 0x7FFFFFFF)
            break
    if icons is None:
        return set()

    hashes = set()
    count = read_uint(data, icons + 12, 2) + read_uint(data, icons + 14, 2)
    for index in range(count):
        entry = icons + 16 + index * 8
        sub = read_uint(data, entry + 4, 4)
        if not sub & 0x80000000:
            continue
        leaf = base + (sub & 0x7FFFFFFF)
        leaf_count = read_uint(data, leaf + 12, 2) + read_uint(data, leaf + 14, 2)
        if not leaf_count:
            continue
        data_entry = base + read_uint(data, leaf + 16 + (leaf_count - 1) * 8 + 4, 4)
        image_rva = read_uint(data, data_entry, 4)
        image_size = read_uint(data, data_entry + 4, 4)
        offset = find_section(data, image_rva, sections)
        if offset is not None:
            hashes.add(hashlib.sha256(data[offset:offset + image_size]).hexdigest())
    return hashes


def ico_frames(path):
    import hashlib

    with open(path, "rb") as handle:
        data = handle.read()
    count = read_uint(data, 4, 2)
    hashes = set()
    for index in range(count):
        entry = 6 + index * 16
        size = read_uint(data, entry + 8, 4)
        offset = read_uint(data, entry + 12, 4)
        hashes.add(hashlib.sha256(data[offset:offset + size]).hexdigest())
    return hashes

def main(argv):
    if len(argv) > 2 and argv[2].endswith(".ico"):
        embedded, source = embedded_frames(argv[1]), ico_frames(argv[2])
        print(f"exe frames   : {len(embedded)}")
        print(f"ico frames   : {len(source)}")
        same = embedded == source
        print(f"payloads     : {'identical to app.ico' if same else 'STALE — rebuild needed'}")
        return 0 if same else 1

    types, count, groups = resource_types(argv[1])
    print(f"{argv[1]}")
    print(f"  resource types: {sorted(types)} ({count} entries)")
    print(f"  RT_ICON       : {'yes' if RT_ICON in types else 'NO'}")
    print(f"  RT_GROUP_ICON : {'yes' if RT_GROUP_ICON in types else 'NO'}")

    for group in groups:
        print(f"  icon group    : {len(group['sizes'])} frames, sizes {group['sizes']}")

    return 0 if RT_ICON in types and RT_GROUP_ICON in types else 1


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
