"""从两份官方 Windows x64 ZIP 生成可选的增量附件；原始 ZIP 不会被修改。"""
import argparse
import gzip
import hashlib
import re
import struct
import zipfile
from pathlib import Path

EXE = 'Campus Network Launcher/Campus Network Launcher.exe'
LIMIT = 256 * 1024 * 1024


def read_client(path):
    match = re.fullmatch(r'Campus\.Network\.Launcher\.(v\d+\.\d+\.\d+)\.windows-x64\.zip', path.name)
    if not match:
        raise ValueError('需要标准名称的 Windows x64 正式版 ZIP')
    with zipfile.ZipFile(path) as package:
        if package.namelist().count(EXE) != 1 or not 0 < package.getinfo(EXE).file_size <= LIMIT:
            raise ValueError('主程序缺失、重复或过大')
        return match[1], package.read(EXE)


def chunks(data):
    # 按内容定界，使插入或移除一段资源后，后续不变的运行时仍然能匹配。
    start = 0
    for mark in re.finditer(rb'\xfe[\x00-\x0f]', data):
        end = mark.end()
        if end - start >= 1024:
            yield start, data[start:end]
            start = end
    if start < len(data):
        yield start, data[start:]


def make(old_zip, new_zip, folder):
    base, old = read_client(old_zip)
    target, new = read_client(new_zip)
    if tuple(map(int, base[1:].split('.'))) >= tuple(map(int, target[1:].split('.'))):
        raise ValueError('目标版本必须高于起始版本')
    blocks = {part: offset for offset, part in chunks(old)}
    folder.mkdir(exist_ok=True, parents=True)
    path = folder / f'Campus.Network.Launcher.{target}.from-{base}.windows-x64.delta'
    with path.open('xb') as output, gzip.GzipFile(filename='', fileobj=output, mode='wb', mtime=0) as patch:
        patch.write(b'CNL1' + hashlib.sha256(old).digest() + hashlib.sha256(new).digest())
        patch.write(struct.pack('<i', len(new)))
        for _, part in chunks(new):
            pos = blocks.get(part, -1)
            patch.write(struct.pack('<ii', pos, len(part)))
            if pos < 0:
                patch.write(part)
    print(path, path.stat().st_size, 'bytes;', f'{path.stat().st_size / new_zip.stat().st_size:.1%} of ZIP')
    print('SHA-256:', hashlib.sha256(path.read_bytes()).hexdigest())
    if path.stat().st_size >= new_zip.stat().st_size:
        print('增量包没有节省流量，无需上传。')
    return path


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('old', type=Path)
    parser.add_argument('new', type=Path)
    parser.add_argument('--out', type=Path, required=True)
    args = parser.parse_args()
    make(args.old, args.new, args.out)
