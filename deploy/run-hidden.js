// Runs a program with no window, waits for it, and quits with its exit code, so a scheduled task that starts it
// keeps the program's result in Task Scheduler's Last Run Result. Run it with wscript.exe, which opens no console:
//
//   wscript.exe //B //NoLogo run-hidden.js powershell.exe -NoProfile -File "C:\My scripts\job.ps1" -Name value
//
// The first argument is the program and the rest are its arguments. Windows Script Host takes the double quotes off
// every argument, so each one that is empty or holds a space or a tab is quoted again before it's passed on. Like a
// shortcut, it expands %NAME% environment variables in the arguments.
// (conhost.exe --headless hides the window too, but always reports 0, which would hide every failure.)
var shell = new ActiveXObject("WScript.Shell");

// Quotes an argument the way Windows programs split a command line: backslashes just before the closing quote are
// doubled, so "C:\Some folder\" stays one argument and keeps its last backslash.
function quote(arg) {
    if (arg.length > 0 && !/\s/.test(arg)) return arg;
    return '"' + arg.replace(/(\\*)$/, "$1$1") + '"';
}

var args = WScript.Arguments;
if (args.length === 0) WScript.Quit(87); // nothing to run: Windows' "the parameter is incorrect"

var line = "";
for (var i = 0; i < args.length; i++) line += (i > 0 ? " " : "") + quote(args(i));

var code;
try {
    // 0: no window; true: wait for the program and return its exit code.
    code = shell.Run(line, 0, true);
} catch (e) {
    // The program couldn't start, for example it doesn't exist: Windows' error, such as 0x80070002 for a missing file.
    code = e.number;
}
WScript.Quit(code);
