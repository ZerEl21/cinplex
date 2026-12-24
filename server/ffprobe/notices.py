"""Дополнительные уведомления из заголовков исходных файлов FFmpeg и dav1d."""
import re
from pathlib import Path

terms = re.compile(r'redistribution and use|permission (?:is hereby granted|to use)|'
                   r'above copyright notice|this notice may not|must not be misrepresented', re.I)
comments = re.compile(r'/\*.*?\*/|(?:^[ \t]*(?:;|//)[^\n]*\n)+', re.M | re.S)
for root in (Path('ffmpeg-9.1'), Path('dav1d-1.5.5')):
    notices = {}
    for file in sorted(root.rglob('*')):
        if file.suffix not in {'.c', '.h', '.S', '.asm', '.inc'} or 'tests' in file.parts:
            continue
        text = file.read_text(encoding='utf-8', errors='replace')
        for block in comments.findall(text):
            if terms.search(block) and 'copyright' in block.lower():
                notices.setdefault(block.strip(), []).append(str(file))
    if not notices:
        raise ValueError(f'No notices found in {root}')
    for notice, files in notices.items():
        print('\n'.join(files), notice, '', sep='\n')
