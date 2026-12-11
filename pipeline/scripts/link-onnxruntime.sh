#!/bin/zsh
# macOS DEVELOPMENT ONLY. Windows does not use this script.
#
# On macOS, `import sherpa_onnx` fails in a fresh venv without it. The macOS
# sherpa-onnx wheels link @rpath/libonnxruntime.<ver>.dylib but do not bundle
# it; the pinned onnxruntime wheel ships it under a different install name, so
# preloading it does not satisfy dyld — it has to sit in sherpa's lib/ dir.
# Run it on a dev venv after each `uv sync` that (re)installs sherpa-onnx:
#   cd pipeline && uv sync && scripts/link-onnxruntime.sh .venv
set -euo pipefail
VENV=${1:?usage: link-onnxruntime.sh <venv>}
VENV=${VENV:A}  # absolute: a relative symlink target would dangle
SHERPA_LIB=$("$VENV/bin/python" -c "import importlib.util, pathlib; print(pathlib.Path(importlib.util.find_spec('sherpa_onnx').origin).parent / 'lib')")
ORT_DYLIB=("$VENV"/lib/python*/site-packages/onnxruntime/capi/libonnxruntime.*.dylib(N))
if [[ ${#ORT_DYLIB[@]} -eq 0 ]]; then
    echo "ERROR: libonnxruntime dylib not found in $VENV — the onnxruntime"
    echo "wheel layout changed; diarization will fail. Check the pin in pipeline/pyproject.toml."
    exit 1
fi
ln -sf "${ORT_DYLIB[1]}" "$SHERPA_LIB/"
"$VENV/bin/python" -c "import sherpa_onnx" || { echo "ERROR: sherpa_onnx still fails to import in $VENV"; exit 1; }
