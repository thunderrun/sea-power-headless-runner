# Sea Power Headless Runner

Run a local *Sea Power* scenario without opening a game window. The runner starts the Windows game in Unity batch mode, loads a scenario, advances its simulation clock, and returns a machine-readable result. Use it for repeatable scenario smoke tests or as a starting point for your own local test client.

## Requirements

- A local Windows Steam installation of *Sea Power: Naval Combat in the Missile Age*, Steam running under the account that owns the game, and a GPU that supports Direct3D 11. Windowless runs still use the GPU. In the original lab, Unity's `-nographics` mode failed during menu initialization.
- PowerShell 7.4 or newer, Python 3 on your PATH, a .NET SDK with the .NET Standard 2.1 targeting pack, and the BepInEx 5.4.23.6 Windows x64 archive. Initialization builds the controller against your local game assemblies. The Python client uses the standard library. [BepInEx release](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6)
- Room for a second physical copy of the game. The installation used for development occupied about 19 GiB. Put the lab outside the Steam installation and outside this checkout.

## Quick start

From the repository root in PowerShell, set these paths to match your machine. The tutorial used below ships with the game.

```powershell
$game = Join-Path ${env:ProgramFiles(x86)} 'Steam\steamapps\common\Sea Power'
$loader = Join-Path $HOME 'Downloads\BepInEx_win_x64_5.4.23.6.zip'
$lab = Join-Path $env:LOCALAPPDATA 'SeaPowerHeadlessLab'
$mission = 'original/missions/Tutorials/Officer_Training_1.ini'

.\Initialize-HeadlessLab.ps1 -GameDirectory $game -LoaderZip $loader -LabDirectory $lab
.\Invoke-HeadlessSmoke.ps1 -LabDirectory $lab -Mission $mission -Count 2 -Seconds 5
```

The initializer creates a separate copy with its own Unity product identity and preferences. Each smoke run starts a fresh process with its own mailbox and logs. A successful clock check means the game loaded the scenario and advanced by the requested interval. A mission that is still in progress at that point is a valid smoke-test result.

## Reading a run

Each run prints the directory containing its results. Open `journal.jsonl` for scenario state and clock-step receipts, `launch.json` for process and run IDs, and `unity.log` or `loader.log` for diagnostic output. A step can stop early when the mission ends or pauses for input. Check the recorded reason and actual elapsed simulation time.

To continue past scripted mission notices during unattended runs, pass `-AcknowledgeMessages`. For example, this loads the stock UK02 scenario from your game installation and runs the first minute at 3×.

```powershell
$uk02 = 'original/campaigns/south-atlantic-1982-uk/missions/uk/UK02 Opening off Stanley.ini'
.\Invoke-HeadlessSmoke.ps1 -LabDirectory $lab -Mission $uk02 -Seconds 60 -Speed 3 -AcknowledgeMessages
```

For a custom run, pass an `-OnReady` script block to `Start-HeadlessLab.ps1`. The launcher keeps the process alive for the duration of the block. This example asks the game to advance for a minute and records a receipt about every ten simulated seconds.

```powershell
.\Start-HeadlessLab.ps1 -LabDirectory $lab -Mission $mission -OnReady {
    param($session)
    python .\runner.py $session.mailbox $session.run_id --load --seed 42 `
        --seconds 60 --interval 10 --speed 3 --journal $session.journal
    if ($LASTEXITCODE -ne 0) { throw 'The scenario client failed.' }
}
```

An optional seed initializes the two exposed random generators. Timing can still vary between runs. To test a different scenario, set `$mission` to its INI path relative to the lab copy's `Sea Power_Data/StreamingAssets`. The game resolves the accompanying scenario assets locally.

## Verification

On Windows with Steam build `26712472`, two fresh Officer Training 1 processes each advanced just over five simulated seconds at 1×. Stock UK02 advanced 60.05 simulated seconds at 3× and acknowledged two in-game notices. These checks exercise startup, scenario loading, and clock control.

Run the client regression tests without a game installation using `python -m unittest discover -s tests -v`.
