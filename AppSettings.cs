using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>One CNC machine: where its files go.</summary>
internal sealed class MachineSettings
{
    public string? Name { get; set; }
    public string? CncIpAddress { get; set; }
    public string? DestinationFolder { get; set; }

    /// <summary>Name shown in the menu and the window; the IP address if no name is given.</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? (CncIpAddress ?? string.Empty).Trim() : Name.Trim();

    /// <summary>NC Explorer's folder name for the CNC, e.g. [SUBNET](192,168,200,1).</summary>
    [JsonIgnore]
    public string CncFolder
    {
        get
        {
            var ip = (CncIpAddress ?? string.Empty).Trim();
            return ip.StartsWith('[') ? ip : $"[SUBNET]({ip.Replace('.', ',')})";
        }
    }

    [JsonIgnore]
    public string[] DestinationParts =>
        (DestinationFolder ?? string.Empty)
            .Split('/', '\\')
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToArray();

    /// <summary>For display, e.g. "192.168.200.1 > MEMORY CARD".</summary>
    [JsonIgnore]
    public string TargetDescription => $"{CncIpAddress?.Trim()} > {string.Join(" > ", DestinationParts)}";
}

/// <summary>
/// User-editable settings in MitsubishiUploader.settings.json next to the exe.
/// Read at the start of every upload, so edits apply to the next upload without a rebuild.
/// </summary>
internal sealed class AppSettings
{
    public const string FileName = "MitsubishiUploader.settings.json";
    public const string DefaultIpAddress = "192.168.200.1";
    public const string DefaultFolder = "MEMORY CARD";

    /// <summary>Name of the machine when the file uses the older single-machine format.</summary>
    public const string SingleMachineName = "CNC";

    /// <summary>Characters a machine name cannot contain (it is passed on the command line by the right-click menu).</summary>
    private static readonly char[] NameForbidden = { '"', '\\', '%' };

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, FileName);

    public List<MachineSettings>? Machines { get; set; }

    // Older single-machine format (version 3.1 and before). Still read when there is no "Machines" list.
    public string? CncIpAddress { get; set; }
    public string? DestinationFolder { get; set; }

    public string? NcExplorerHost { get; set; } = "NCExplorer";
    public int NcExplorerPort { get; set; } = 1217;
    public string? UserName { get; set; } = "MITSUBISHI";
    public string? Password { get; set; } = "CNC";

    private const string Template = """
        {
          // CNC machines. One block in { } per machine, with a comma between blocks.
          //   Name:              shown in the right-click menu: Mitsubishi Uploader > Name
          //   CncIpAddress:      IP address of the CNC, as shown in NC Explorer
          //   DestinationFolder: folder on the CNC to copy files into. Use / for a subfolder,
          //                      for example "MEMORY CARD/PROGRAMS". The folder must already exist.
          "Machines": [
            {
              "Name": "CNC 1",
              "CncIpAddress": "192.168.200.1",
              "DestinationFolder": "MEMORY CARD"
            }

            // To add a machine, remove the // in front of the lines below and change the values.
            // Keep the comma in front of the {.
            // ,{
            //   "Name": "CNC 2",
            //   "CncIpAddress": "192.168.200.2",
            //   "DestinationFolder": "MEMORY CARD"
            // }
          ],

          // NC Explorer connection. Normally there is no need to change these.
          "NcExplorerHost": "NCExplorer",
          "NcExplorerPort": 1217,
          "UserName": "MITSUBISHI",
          "Password": "CNC"
        }

        """;

    private static readonly JsonSerializerOptions Options = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
    };

    private List<MachineSettings>? machineList;

    /// <summary>The machines, in the order of the file. Always at least one.</summary>
    [JsonIgnore]
    public IReadOnlyList<MachineSettings> AllMachines => machineList ??= BuildMachineList();

    /// <summary>For display: the first machine, e.g. "192.168.200.1 > MEMORY CARD".</summary>
    [JsonIgnore]
    public string TargetDescription => AllMachines[0].TargetDescription;

    /// <summary>Reads and checks the file. Creates it with default values if it does not exist yet.</summary>
    /// <exception cref="SettingsException">The file cannot be read or has a wrong value.</exception>
    public static AppSettings Load(string path)
    {
        if (!File.Exists(path))
        {
            TryCreate(path);
            return new AppSettings();
        }

        AppSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Options);
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is long line ? $" (line {line + 1})" : string.Empty;
            throw new SettingsException($"{FileName} is not written correctly{where}. Check quotes, commas and brackets.");
        }
        catch (Exception ex)
        {
            throw new SettingsException($"Cannot read {FileName}: {ex.Message}");
        }

        settings ??= new AppSettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Writes the default file if it is missing. Returns false if it cannot be written.</summary>
    public static bool TryCreate(string path)
    {
        try
        {
            if (!File.Exists(path))
                File.WriteAllText(path, Template.Replace("\n", "\r\n"));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The machine with this name (not case-sensitive); the first machine if <paramref name="name"/> is empty.</summary>
    /// <exception cref="SettingsException">No machine has this name.</exception>
    public MachineSettings FindMachine(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return AllMachines[0];
        return AllMachines.FirstOrDefault(m => string.Equals(m.DisplayName, name.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SettingsException($"There is no machine named \"{name.Trim()}\" in {FileName}.");
    }

    /// <summary>Connection settings for one machine (the first one if <paramref name="machine"/> is empty).</summary>
    public FtpSettings ToFtpSettings(string? machine = null)
    {
        var target = FindMachine(machine);
        return new(NcExplorerHost!.Trim(), NcExplorerPort, UserName ?? string.Empty, Password ?? string.Empty,
            new[] { target.CncFolder }.Concat(target.DestinationParts).ToArray());
    }

    private List<MachineSettings> BuildMachineList()
    {
        if (Machines is not null)
            return Machines.Where(m => m is not null).ToList();

        // Older file with one machine at the top level.
        return new List<MachineSettings>
        {
            new()
            {
                Name = SingleMachineName,
                CncIpAddress = CncIpAddress ?? DefaultIpAddress,
                DestinationFolder = DestinationFolder ?? DefaultFolder,
            },
        };
    }

    private void Validate()
    {
        var machines = AllMachines;
        if (machines.Count == 0)
            throw new SettingsException("\"Machines\" is empty. Add at least one machine.");

        // The older format has a single, unnamed machine: keep its messages short.
        var named = Machines is not null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < machines.Count; i++)
        {
            var machine = machines[i];
            var label = named ? $"Machine {i + 1}{(string.IsNullOrWhiteSpace(machine.Name) ? "" : $" (\"{machine.Name.Trim()}\")")}: " : string.Empty;

            var ip = (machine.CncIpAddress ?? string.Empty).Trim();
            if (ip.Length == 0)
                throw new SettingsException($"{label}CncIpAddress is missing (example: {DefaultIpAddress}).");
            if (!ip.StartsWith('[') && !IsIPv4(ip))
                throw new SettingsException($"{label}CncIpAddress \"{ip}\" is not a valid IP address (example: {DefaultIpAddress}).");

            machine.DestinationFolder ??= DefaultFolder;
            if (machine.DestinationParts.Length == 0)
                throw new SettingsException($"{label}DestinationFolder is empty (example: {DefaultFolder}).");

            var name = machine.DisplayName;
            if (name.IndexOfAny(NameForbidden) >= 0)
                throw new SettingsException($"{label}the name cannot contain \" \\ or %.");
            if (!names.Add(name))
                throw new SettingsException($"Two machines are named \"{name}\". Give each machine its own name.");
        }

        if (string.IsNullOrWhiteSpace(NcExplorerHost))
            throw new SettingsException("NcExplorerHost is empty (normally: NCExplorer).");

        if (NcExplorerPort is < 1 or > 65535)
            throw new SettingsException($"NcExplorerPort {NcExplorerPort} is not valid (normally: 1217).");
    }

    private static bool IsIPv4(string value) =>
        value.Split('.').Length == 4
        && IPAddress.TryParse(value, out var address)
        && address.AddressFamily == AddressFamily.InterNetwork;
}

internal sealed class SettingsException : Exception
{
    public SettingsException(string message) : base(message) { }
}
