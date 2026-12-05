/*
 * Copyright (c) 2023 Proton AG
 *
 * This file is part of ProtonVPN.
 *
 * ProtonVPN is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * ProtonVPN is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with ProtonVPN.  If not, see <https://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using ProtonVPN.Logging.Contracts;

namespace ProtonVPN.Common.Legacy.OS.Processes;

public class SystemProcesses : IOsProcesses
{
    private readonly ILogger _logger;

    // Start cmd.exe from System32 by full path, and run it there. A bare "cmd.exe" is looked
    // up in the application and current directories before System32, and cmd.exe itself
    // resolves the programs its command names (e.g. route) in its current directory first,
    // so a planted cmd.exe or command there would run instead.
    private static string CmdPath => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static ProcessStartInfo CmdStartInfo(ProcessStartInfo info)
    {
        info.WorkingDirectory = Environment.SystemDirectory;
        return info;
    }

    public SystemProcesses(ILogger logger)
    {
        _logger = logger;
    }

    public IOsProcess Process(string filename, string arguments)
    {
        var process = CreateProcess(filename, arguments);
        return new SystemProcess(_logger, process);
    }

    public IOsProcess BuildProcess(string filename, IEnumerable<string> arguments = null)
    {
        ProcessStartInfo startInfo = new ProcessStartInfo(filename).StandardInfo();
        foreach (string argument in arguments ?? System.Array.Empty<string>())
        {
            startInfo.ArgumentList.Add(argument);
        }
        return new SystemProcess(_logger, new Process { StartInfo = startInfo, EnableRaisingEvents = true });
    }

    public IOsProcess BuildElevatedProcess(string filename, IEnumerable<string> arguments = null)
    {
        ProcessStartInfo startInfo = new ProcessStartInfo
        {
            FileName = filename,
            CreateNoWindow = true,
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Environment.CurrentDirectory,
        };
        foreach (string argument in arguments ?? System.Array.Empty<string>())
        {
            startInfo.ArgumentList.Add(argument);
        }
        return new SystemProcess(_logger, new Process { StartInfo = startInfo, EnableRaisingEvents = true });
    }

    public IOsProcess BuildCommandLineProcess(IEnumerable<string> arguments = null)
    {
        return new CmdOutputProcess(_logger, new Process
        {
            StartInfo = CmdStartInfo(new ProcessStartInfo(CmdPath, arguments ?? System.Array.Empty<string>()).NoRedirectInfo()),
        });
    }

    public IOsProcess ElevatedProcess(string filename, string arguments)
    {
        var process = CreateElevatedProcess(filename, arguments);
        return new SystemProcess(_logger, process);
    }

    public IOsProcess CommandLineProcess(string arguments)
    {
        return new CmdOutputProcess(_logger, new Process
        {
            StartInfo = CmdStartInfo(new ProcessStartInfo(CmdPath, arguments).NoRedirectInfo())
        });
    }

    public IOsProcess ElevatedCommandLineProcess(string arguments)
    {
        return new CmdOutputProcess(_logger, new Process
        {
            StartInfo = CmdStartInfo(new ProcessStartInfo(CmdPath, arguments).ElevatedInfo())
        });
    }

    public IOsProcess[] ProcessesByName(string filename)
    {
        var name = GetProcessName(filename);
        return GetProcessesByName(name).Select(p => (IOsProcess)new SystemProcess(_logger, p)).ToArray();
    }

    public IOsProcess[] ProcessesByPath(string path)
    {
        var filename = Path.GetFileNameWithoutExtension(path) ?? string.Empty;
        var list = System.Diagnostics.Process.GetProcessesByName(filename);
        var result = new List<IOsProcess>();

        foreach (var p in list)
        {
            try
            {
                if (p.MainModule?.FileName == path)
                {
                    result.Add(new SystemProcess(_logger, p));
                }
                else
                {
                    p.Dispose();
                }
            }
            catch (Win32Exception)
            {
                p.Dispose();
            }
        }

        return result.ToArray();
    }

    public void Open(string filename)
    {
        try
        {
            System.Diagnostics.Process.Start(new ProcessStartInfo
            {
                FileName = filename,
                UseShellExecute = true
            });
        }
        catch (Win32Exception)
        {
        }
    }

    private Process CreateProcess(string filename, string arguments)
    {
        return new Process
        {
            StartInfo = new ProcessStartInfo(filename, arguments).StandardInfo(),
            EnableRaisingEvents = true
        };
    }

    private Process CreateElevatedProcess(string filename, string arguments)
    {
        return new Process
        {
            StartInfo =
            {
                FileName = filename,
                Arguments = arguments,
                CreateNoWindow = true,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.CurrentDirectory
            },
            EnableRaisingEvents = true
        };
    }

    private Process[] GetProcessesByName(string name)
    {
        return System.Diagnostics.Process.GetProcessesByName(name);
    }

    private string GetProcessName(string filename)
    {
        return Path.GetFileNameWithoutExtension(filename);
    }
}
