"""SamirBeam — launcher file. Double-click it or run: pythonw SamirRemote.pyw"""
import os
import sys
import traceback

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))


def main():
    if "--selftest" in sys.argv:                 # 6.7: build check (GitHub) — no window, report to a file
        i = sys.argv.index("--selftest")
        report = sys.argv[i + 1] if len(sys.argv) > i + 1 else os.path.join(os.getcwd(), "selftest.txt")
        from app.selftest import run as selftest
        sys.exit(selftest(report))
    try:
        from app.ui_main import run
        run()
    except Exception:
        err = traceback.format_exc()
        log_dir = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "SamirRemote")
        try:
            os.makedirs(log_dir, exist_ok=True)
            with open(os.path.join(log_dir, "error.log"), "a", encoding="utf-8") as f:
                f.write(err + "\n")
        except OSError:
            pass
        try:
            import tkinter
            from tkinter import messagebox
            r = tkinter.Tk()
            r.withdraw()
            messagebox.showerror("SamirBeam — xəta / error", err[-1500:])
        except Exception:
            print(err, file=sys.stderr)


if __name__ == "__main__":
    main()
