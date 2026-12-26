"""Reads the official Lua files: the one place that knows their encoding, their comments and where a function ends."""
import re
from pathlib import Path

FUNCTION = re.compile(r'^[ \t]*function[ \t]+(\w+)[ \t]*\([^)\n]*\)?', re.M)


def read_source(path):
    """The text of a script without its comments, which hold legacy Korean; no string literal of these files contains "--"."""
    text = Path(path).read_text(encoding='cp949', errors='replace').replace('\r', '').replace('\0', '')
    text = re.sub(r'--\[\[.*?\]\]', '', text, flags=re.S)
    return '\n'.join(line.split('--', 1)[0].rstrip() for line in text.split('\n'))


def functions_of(source):
    """{name: text, from "function" to its "end"} of a source read by read_source; the last definition of a name wins."""
    starts = list(FUNCTION.finditer(source))
    functions = {}
    for index, match in enumerate(starts):
        lines = source[match.start():starts[index + 1].start() if index + 1 < len(starts) else len(source)].split('\n')
        while lines and not re.search(r'\bend$', lines[-1]):
            lines.pop()
        if lines:
            functions[match[1]] = '\n'.join(line for line in lines if line)
    return functions


def read_functions(path):
    return functions_of(read_source(path))


def calls(body):
    """The names a function calls, or names as the trigger of a menu."""
    return re.findall(r'\b(\w+)\s*\(', body)


def closure(functions, roots, called=calls):
    """The roots and every function they reach among `functions`."""
    reached, pending = set(), [name for name in roots if name in functions]
    while pending:
        name = pending.pop()
        if name not in reached:
            reached.add(name)
            pending.extend(call for call in called(functions[name]) if call in functions)
    return reached
