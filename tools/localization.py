"""Compile shared UI catalogs. Run after editing locales/*.json; --check is CI-safe.

English source text is the message ID (gettext style). Untranslated/changed text falls
back to the source. Catalogs never contain setting keys, paths or network values.
Only the Python standard library is needed; the generated C table is committed.

The table is part of the game: every player's game is built again when it changes. So it holds only the messages the
game itself can show (game_catalogs: those whose English text is in runtime/), and the characters of
locales/game_glyphs.txt: a translation of the launcher's own text leaves it as it is, and rebuilds nothing.
"""
import argparse
import json
from pathlib import Path
import re
import string

ROOT = Path(__file__).resolve().parent.parent
OUTPUT = ROOT / 'runtime/ui_catalog.generated.h'
GLYPHS = ROOT / 'locales/game_glyphs.txt'   # (one line; names of players and mods are drawn with them too)
PRINTF = re.compile(r'%(?:[-+ #0]*)(?:\d+|\*)?(?:\.(?:\d+|\*))?(?:hh|ll|[hljztL])?[diuoxXfFeEgGaAcspn%]')


def placeholders(text):
    c = []
    for match in PRINTF.finditer(text):
        if match[0] == '%%':
            continue
        # A prose percentage such as "80% strength" is not a printf conversion.
        # Keep real conversions adjacent to digits, such as "2%s", visible to validation.
        if match.start() and text[match.start() - 1].isdigit() and re.match(r'% +[A-Za-z]{2,}', text[match.start():]):
            continue
        c.append(match[0])
    try:
        net = sorted((name, spec, conv) for _, name, spec, conv in string.Formatter().parse(text) if name is not None)
    except ValueError as e:
        raise ValueError(f'invalid braces: {text!r}') from e
    return c, net


def load_catalogs(folder=None):
    catalogs = []
    for path in sorted((folder or ROOT / 'locales').glob('*.json')):
        def unique(pairs):
            out = {}
            for key, value in pairs:
                if key in out:
                    raise ValueError(f'{path.name}: duplicate key {key!r}')
                out[key] = value
            return out
        data = json.loads(path.read_text(encoding='utf-8'), object_pairs_hook=unique)
        if not re.fullmatch(r'[a-z]{2,3}(?:-[A-Za-z0-9]+)*', path.stem):
            raise ValueError(f'invalid locale: {path.stem}')
        if not isinstance(data.get('name'), str) or not isinstance(data.get('messages'), dict):
            raise ValueError(f'{path.name}: expected name and messages')
        for source, target in data['messages'].items():
            if not source or not isinstance(target, str) or not target or '\0' in source + target:
                raise ValueError(f'{path.name}: invalid message {source!r}')
            if placeholders(source) != placeholders(target):
                raise ValueError(f'{path.name}: changed placeholders in {source!r}')
        catalogs.append((path.stem, data))
    if not any(code == 'en' for code, _ in catalogs):
        raise ValueError('English fallback (en.json) is required')
    return sorted(catalogs, key=lambda item: (item[0] != 'en', item[0]))


def c_string(text):
    # UTF-8 bytes as octal: independent of the C compiler's source/execution code page.
    return '"' + ''.join(chr(b) if 32 <= b < 127 and b not in (34, 92) else f'\\{b:03o}' for b in text.encode()) + '"'


def expanded_messages(messages):
    result = dict(messages)
    for source, text in messages.items():
        if '%' not in source and '{' not in source:
            result.setdefault(source.upper(), text)
    return result


C_TOKEN = re.compile(r'''/\*.*?\*/|//[^\n]*|"((?:\\.|[^"\\\n])*)"|'(?:\\.|[^'\\\n])*'|[^\s"'/]+|\S''', re.S)


C_ESCAPE = re.compile(rb'\\(?:x([0-9a-fA-F]+)|([0-7]{1,3})|(.))', re.S)
C_LETTERS = {b'n': b'\n', b't': b'\t', b'r': b'\r', b'a': b'\a', b'b': b'\b', b'f': b'\f', b'v': b'\v'}


def unescape(m):
    if m[1] or m[2]:
        return bytes([(int(m[1], 16) if m[1] else int(m[2], 8)) & 255])
    return C_LETTERS.get(m[3], m[3])


def c_literals(source):
    """The string literals of C source, adjacent ones as the one string they are to the compiler."""
    found, parts = set(), []
    for token in C_TOKEN.finditer(source):
        if token[1] is not None:
            parts.append(C_ESCAPE.sub(unescape, token[1].encode()).decode('utf-8', 'replace'))
        elif not token[0].startswith(('/*', '//')) and parts:
            found.add(''.join(parts))
            parts = []
    return found | {''.join(parts)}


def runtime_literals(folder=None):
    found = set()
    for path in sorted((folder or ROOT / 'runtime').rglob('*')):
        if path.suffix in ('.c', '.h', '.m', '.mm', '.cpp') and path != OUTPUT:
            found |= c_literals(path.read_text(encoding='utf-8', errors='replace'))
    return found


def game_catalogs(catalogs, literals=None):
    """catalogs with only the messages the game can show: their English text (or its capitals) is a string of runtime/,
    or what one of its printf formats can write (the menu translates some values after they are written)."""
    literals = runtime_literals() if literals is None else literals
    formats = []
    for text in literals:
        words = PRINTF.split(text)
        if len(words) > 1 and re.search('[A-Za-z]{2}', ''.join(words)):
            kinds = [r'[-+]?[0-9.]+' if m[0][-1] in 'diufFeEgG' else '%' if m[0] == '%%' else '.+' for m in PRINTF.finditer(text)]
            formats.append(re.escape(words[0]) + ''.join(k + re.escape(w) for k, w in zip(kinds, words[1:])))
    written = re.compile('|'.join(f'(?:{f})' for f in sorted(formats)) or r'(?!)')
    return [(code, {**data, 'messages': {k: v for k, v in data['messages'].items()
                                         if k in literals or k.upper() in literals or written.fullmatch(k)}})
            for code, data in catalogs]


def catalog_glyphs(catalogs):
    """The characters the game's font has, for the messages of catalogs (game_catalogs) and for names."""
    texts = [GLYPHS.read_text(encoding='utf-8')]
    texts += [text for _, data in catalogs for text in [data['name'], *data['messages'], *data['messages'].values()]]
    return sorted({ord(c) for text in texts for c in text if ord(c) >= 128})


def table_glyphs():
    """The characters of the committed table: a build's font is made for the table it is built with."""
    found = re.search(r'ui_glyphs\[\] = \{([0-9,]*)\}', OUTPUT.read_text(encoding='utf-8'))
    return [int(n) for n in found[1].split(',') if n]


def font_layout(catalogs=None):
    glyphs = table_glyphs() if catalogs is None else catalog_glyphs(game_catalogs(catalogs))
    cell_w, cell_h, columns = 24, 48, 64
    rows = (96 + len(glyphs) * 2 + columns - 1) // columns
    return cell_w, cell_h, columns, rows, glyphs


def generate(catalogs, literals=None):
    catalogs = game_catalogs(catalogs, literals)
    lines = ['/* Generated by tools/localization.py; edit locales/*.json, not this file. */', '#pragma once',
             'typedef struct { const char *source, *text; } UiMessage;',
             'typedef struct { const char *code, *name; const UiMessage *messages; unsigned count; } UiCatalog;']
    for i, (_, data) in enumerate(catalogs):
        messages = sorted(expanded_messages(data['messages']).items())
        if messages:
            lines.append(f'static const UiMessage ui_messages_{i}[] = {{')
            lines.extend('    {' + c_string(k) + ', ' + c_string(v) + '},' for k, v in messages)
            lines.append('};')
    lines.append('static const UiCatalog ui_catalogs[] = {')
    for i, (code, data) in enumerate(catalogs):
        table = f'ui_messages_{i}' if data['messages'] else 'NULL'
        lines.append(f'    {{{c_string(code)}, {c_string(data["name"])}, {table}, {len(expanded_messages(data["messages"]))}}},')
    lines.extend(['};', '#define UI_CATALOG_COUNT (sizeof ui_catalogs / sizeof *ui_catalogs)'])
    glyphs = catalog_glyphs(catalogs)
    lines.append('static const unsigned ui_glyphs[] = {' + ','.join(map(str, glyphs)) + '};')
    lines.extend([f'#define UI_GLYPH_COUNT {len(glyphs)}', '#define UI_FONT_COLS 64',
                  '#define UI_FONT_ROWS ((96 + UI_GLYPH_COUNT * 2 + UI_FONT_COLS - 1) / UI_FONT_COLS)'])
    return '\n'.join(lines) + '\n'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true', help='validate catalogs and reject stale generated output')
    args = parser.parse_args()
    try:
        catalogs = load_catalogs()
        result = generate(catalogs)
        if args.check:
            if not OUTPUT.exists() or OUTPUT.read_text(encoding='utf-8') != result:
                parser.exit(1, 'UI catalogs are stale (locales/*.json changed, or a text of runtime/ that they translate); '
                                'run python tools/localization.py\n')
        else:
            OUTPUT.write_text(result, encoding='utf-8', newline='\n')
        print(f'UI catalogs valid: {len(catalogs)} languages, {sum(len(d["messages"]) for _, d in catalogs)} translations')
    except (ValueError, OSError) as e:
        parser.exit(1, f'{e}\n')


if __name__ == '__main__':
    main()
