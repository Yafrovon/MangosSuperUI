# MangosSuperUI — Installation Guide

> **Audience:** Someone with a working [SuperUI-Core](https://github.com/Yafrovon/SuperUI-Core) 1.12.1 server (compiled, databases populated, able to log in and play). This guide does NOT cover compiling SuperUI-Core or populating the world database — use the build and database instructions in the SuperUI-Core repository first.
>
> ⚠️ **Before you can reach that "logs in and plays" state, SuperUI-Core needs a few database fixes that stock VMaNGOS lacks.** The compiled core will refuse to finish loading the world without them — mangosd terminates during startup. They are owned and documented by the SuperUI-Core repository (its [`INSTALL.md`](https://github.com/Yafrovon/SuperUI-Core/blob/development/INSTALL.md)); **[Step 0](#step-0-superui-core-database-prerequisites-required)** below summarizes them and how to verify. If you already have a server that logs in and plays, you've done them — skim Step 0 to confirm, then continue at Step 1.

> **For AI assistants helping with installation:** This guide was written with hard-won gotchas from real deployments. Every warning box exists because someone hit that exact problem. Pay special attention to the ⚠️ blocks — they document SuperUI-Core-specific quirks that aren't documented anywhere else. If a user reports "RA authentication always fails", check the RA account's gmlevel against `Ra.MinLevel` in mangosd.conf FIRST. `Ra.MinLevel` defaults to 6 when absent, and the `Ra.MinAccountLevel` key in the default config is ignored.

> **Database:** SuperUI-Core works with MySQL 5.5+ or MariaDB 10.x+. Most Linux installs use MariaDB. MangosSuperUI uses the `MySqlConnector` .NET library which speaks the same wire protocol to either.
> 
> **Compatibility names:** Internal settings and database identifiers such as `Vmangos:*` and `vmangos_admin`, plus existing `/vmangos/` directory examples, are legacy application names. Keep them unchanged when following this guide.

---

## Part 1: SuperUI-Core Prerequisites

These steps prepare your SuperUI-Core server for MangosSuperUI. Complete them in order.


**PLEASE BE AWARE THAT THIS SETUP IS VALID AND TESTED FOR LINUX ONLY. YOU  CAN USE WSL ON WINDOWS (IT'S FREE, YOU RUN IT FROM POWERSHELL) - IT'S JUST A BIT MORE PAINFUL TO SETUP THE CONNECTIONS. MY RECOMMANDATION IS THAT YOU RUN THIS ON A SEPARATE PHYSICAL MACHINE AND PICK SOMETHING LIKE UBUNTU LTS OR LINT (THESE ARE LINUX OPERATING SYSTEMS.**

---

### Step 0: SuperUI-Core Database Prerequisites (Required)

SuperUI-Core needs a few schema fixes that stock VMaNGOS doesn't have — without them the
**core itself** (not MangosSuperUI) fails to finish loading the world and mangosd exits.
These are owned and documented by the **SuperUI-Core** repository, not here:

> **See [SuperUI-Core `INSTALL.md`](https://github.com/Yafrovon/SuperUI-Core/blob/development/INSTALL.md) → "Apply the SuperUI-Core schema deltas".**
> It covers the `playerbot` 12-column fix (fresh installs get it from `sql/characters.sql`;
> existing DBs apply `sql/migrations/20260820120000_characters.sql`) and the shared
> `vmangos_admin` prerequisite tables, including boot-critical
> `lootifier_generated_items` and MangosSuperUI's durable bot combat-loadout queue.

**If your SuperUI-Core server already logs in and plays, you have already done this** — skip
ahead. If mangosd is terminating during startup, do the SuperUI-Core steps first, then return here.

You can confirm both prerequisites are in place:

```bash
mysql -u mangos -pmangos -e "SELECT COUNT(*) AS playerbot_cols FROM information_schema.COLUMNS WHERE TABLE_SCHEMA='characters' AND TABLE_NAME='playerbot';"
mysql -u mangos -pmangos -e "SELECT 'lootifier ok' FROM vmangos_admin.lootifier_generated_items LIMIT 0;"
```

The first should report **12** columns; the second should return without a `1146` error.

> **Note on `vmangos_admin`:** the second check above touches the `vmangos_admin` database, which
> MangosSuperUI also uses (Step 12). SuperUI-Core needs `lootifier_generated_items` inside it at
> world-load, so on a fresh install you create that database during the SuperUI-Core steps — well
> before MangosSuperUI's own first boot. Step 12 then just verifies it and adds the grant.

---

### Step 1: Identify Your SuperUI-Core Paths

You need to know where your SuperUI-Core installation lives. Run these commands and note the results.

**Find your mangosd.conf:**

```bash
find / -name "mangosd.conf" 2>/dev/null
```

**Find your binary directory:**

```bash
find / -name "mangosd" -type f -executable 2>/dev/null
```

> You may see multiple results (e.g. one in `build/` and one in `run/bin/`). You want the one in your **runtime** directory — typically something like `/home/YOU/vmangos/run/bin/`, NOT the one inside a `build/` directory.

**Find your realmd binary name:**

```bash
ls YOUR_BIN_DIRECTORY/ | grep realmd
```

**Note your OS username:**

```bash
whoami
```

Write down these values — you'll use them throughout this guide:

| Item                            | Your Value     |
| ------------------------------- | -------------- |
| OS Username                     | ______________ |
| mangosd.conf path               | ______________ |
| Binary directory (the run/ one) | ______________ |
| mangosd binary name             | ______________ |
| realmd binary name              | ______________ |

---

### Step 2: Verify Your Binary Names

The mangosd binary might be named `mangosd` or `mangosd-main` depending on your build. Check:

```bash
ls -la YOUR_BIN_DIRECTORY/ | grep -E "mangosd|realmd"
```

Note the exact filenames — you'll need them for the systemd service files.

> ⚠️ **Process Name vs Binary Name:** The file on disk may be named `mangosd`, but once running, the OS may report the process as `mangosd-main` (or vice versa). This matters because MangosSuperUI detects running processes by name. You can discover the actual process name with `cat /proc/$(pgrep -f mangosd)/comm` while the server is running. MangosSuperUI v1.1+ auto-scans `/proc` as a fallback, and the Dashboard's **Diagnose** button will detect and report this mismatch automatically.

---

### Step 3: Configure Remote Access (RA) in mangosd.conf

MangosSuperUI communicates with mangosd through the Remote Access (RA) TCP interface. You must enable it.

**Open mangosd.conf:**

```bash
nano YOUR_MANGOSD_CONF_PATH
```

**Find the RA settings:** Press `Ctrl+W` and search for `Ra.Enable`.

> **Note:** The first match will likely land you in a block of **comments** (lines starting with `#`, shown in blue text in nano). These are documentation lines, not the actual settings. Press `Ctrl+W` again and hit Enter to search forward — keep searching until you find the **uncommented** lines that look like `Ra.Enable = 0` (no `#` at the start).

**Set these values:**

```
Ra.Enable = 1
Ra.Restricted = 0
```

**Add a new line** directly after `Ra.Restricted`. It is not in the default config file, so type it exactly:

```
Ra.MinLevel = 6
```

> **Why:** The SuperUI-Core source code (`RASocket.cpp`) reads `Ra.MinLevel` to decide the minimum GM level for RA access. Since the January 2026 network rewrite (upstream commit `28818aabd`), the `.dist` config file documents `Ra.MinAccountLevel` instead, but the code never reads that key. Your `Ra.MinAccountLevel = 3` line therefore does nothing. When `Ra.MinLevel` is absent, mangosd falls back to 6 (administrator), so any RA account below gmlevel 6 is refused. Setting `Ra.MinLevel = 6` makes that admin-only rule explicit. The account you create in Step 5 is gmlevel 6, so it passes. Only lower the value if you deliberately want lower-ranked GM accounts to have console access.

**Save and exit:** `Ctrl+O`, Enter, `Ctrl+X`.

**Verify your changes:**

```bash
grep -E "^Ra\." YOUR_MANGOSD_CONF_PATH
```

Expected output:

```
Ra.Enable = 1
Ra.IP = 0.0.0.0
Ra.Port = 3443
Ra.MinAccountLevel = 3
Ra.Restricted = 0
Ra.MinLevel = 6
```

---

### Step 4: Create systemd Services

SuperUI-Core needs to run as system services so MangosSuperUI can start/stop/restart them.

> **Important:** mangosd reads from stdin. If systemd provides no stdin, mangosd receives EOF and shuts down immediately. The service file uses `StandardInput=tty-force` to prevent this.

**Create the mangosd service:**

Before pasting, replace the four placeholders below with your values from Step 1:

- `YOUR_USERNAME` → your OS username
- `YOUR_BIN_DIRECTORY` → your binary directory path (two occurrences)
- `YOUR_MANGOSD_BINARY` → your mangosd binary name

```bash
sudo tee /etc/systemd/system/mangosd.service > /dev/null << 'EOF'
[Unit]
Description=SuperUI-Core World Server (mangosd)
After=mysql.service mariadb.service
Wants=mysql.service mariadb.service

[Service]
Type=simple
User=YOUR_USERNAME
WorkingDirectory=YOUR_BIN_DIRECTORY
ExecStart=YOUR_BIN_DIRECTORY/YOUR_MANGOSD_BINARY
Restart=on-failure
RestartSec=10
StandardInput=tty-force
TTYPath=/dev/tty20

[Install]
WantedBy=multi-user.target
EOF
```

> This command produces no output on success. That's normal.

**Verify it wrote correctly:**

```bash
cat /etc/systemd/system/mangosd.service
```

Confirm your paths and username appear correctly in the output.

**Create the realmd service:**

Same process — replace `YOUR_USERNAME`, `YOUR_BIN_DIRECTORY`, and `YOUR_REALMD_BINARY`:

```bash
sudo tee /etc/systemd/system/realmd.service > /dev/null << 'EOF'
[Unit]
Description=SuperUI-Core Auth Server (realmd)
After=mysql.service mariadb.service
Wants=mysql.service mariadb.service

[Service]
Type=simple
User=YOUR_USERNAME
WorkingDirectory=YOUR_BIN_DIRECTORY
ExecStart=YOUR_BIN_DIRECTORY/YOUR_REALMD_BINARY
Restart=on-failure
RestartSec=10

[Install]
WantedBy=multi-user.target
EOF
```

**Verify:**

```bash
cat /etc/systemd/system/realmd.service
```

**Enable the services:**

```bash
sudo systemctl daemon-reload
sudo systemctl enable mangosd realmd
```

> Do NOT start the services yet — we need to create the RA account first (Step 5).

---

### Step 5: Create the RA Account

MangosSuperUI needs a game account with GM level 6 to authenticate with RA. Level 6 is the highest GM level in SuperUI-Core and ensures full access to all RA commands. This account **must** be created through the mangosd console — creating accounts via raw SQL does not generate the required password hash (SRP6) and RA authentication will always fail.

**Install screen** (if not already installed):

```bash
sudo apt install screen -y
```

**Start a screen session:**

```bash
screen -S mangosd-setup
```

This drops you into a new shell inside screen.

**Start mangosd manually:**

```bash
cd YOUR_BIN_DIRECTORY && ./YOUR_MANGOSD_BINARY
```

**Wait for the `mangos>` prompt to appear** (approximately 10-15 seconds). You will see loading messages scroll by.

**Create the account — pick a username and password and write them down:**

```
.account create YOUR_RA_USERNAME YOUR_RA_PASSWORD
```

**Set GM level:**

```
.account set gmlevel YOUR_RA_USERNAME 6
```

> **Write down the RA username and password now.** You will need them during the setup script in Part 2. These are the only values the setup script cannot auto-discover.

**Shut down mangosd cleanly:**

```
.server shutdown 0
```

**Wait for mangosd to fully shut down** (you'll see "Halting process..." messages and eventually return to a shell prompt).

**Exit the screen session:**

```
exit
```

> **Important:** After exiting screen, your terminal may look garbled — the cursor may be at the top of the screen with stale text visible. This is a known screen artifact. **Close your terminal window and reconnect via SSH.** Everything is fine; the display is just confused.

---

### Step 6: Start the Services

```bash
sudo systemctl start realmd
```

```bash
sudo systemctl start mangosd
```

**Wait 15-20 seconds** for mangosd to fully load, then verify each one:

```bash
sudo systemctl status mangosd --no-pager
```

```bash
sudo systemctl status realmd --no-pager
```

Both should show `Active: active (running)`.

---

### Step 7: Verify RA Connectivity

```bash
telnet 127.0.0.1 3443
```

You should see:

```
Welcome to World of Warcraft!
Patch 1.12: Drums of War is now live!
Username:
```

Enter your RA username. When prompted, enter your RA password. If you see `+Logged in.` and `mangos>`, RA is working.

Type `.server info` to confirm commands work, then exit with `Ctrl+]` and type `quit`.

**If authentication fails:** Check that your account's gmlevel is at least `Ra.MinLevel` (6 when the key is absent; `Ra.MinAccountLevel` is ignored), and that you restarted mangosd after any conf change. Also verify your account was created with `.account create` in the mangosd console (not via raw SQL) and has gmlevel 6.

---

### Step 8: Configure sudo for MangosSuperUI

> **Do this step now, and know that Step 13 will extend it.**
>
> The line below grants service lifecycle control, which is what Steps 9–12
> need. Later, `setup-mangossuperui.sh` (Step 13) **regenerates this same file**
> with an additional grant for a root-owned privileged helper — that second
> grant is what lets SuperUI raise mangosd's **descriptor limit** from the web
> UI instead of you editing systemd files by hand.
>
> That limit matters more than it sounds: it defaults to 1024, and since every
> bot holds one bridge socket in the world process, it caps the fleet near 990
> bots regardless of CPU or RAM.
>
> Running setup is therefore not optional on a bot server, and it is safe to
> re-run at any time — it validates the generated sudoers file with `visudo -c`
> before installing it.

MangosSuperUI needs passwordless sudo access to start/stop/restart the mangosd and realmd services.

```bash
sudo visudo -f /etc/sudoers.d/mangossuperui
```

This opens an editor. Paste this single line (replace `YOUR_USERNAME` with your OS username):

```
YOUR_USERNAME ALL=(ALL) NOPASSWD: /usr/bin/systemctl start mangosd, /usr/bin/systemctl stop mangosd, /usr/bin/systemctl restart mangosd, /usr/bin/systemctl start realmd, /usr/bin/systemctl stop realmd, /usr/bin/systemctl restart realmd, /usr/bin/systemctl status mangosd, /usr/bin/systemctl status realmd
```

**Save and exit:** `Ctrl+X`, then Enter.

**Verify:**

```bash
sudo cat /etc/sudoers.d/mangossuperui
```

You should see your line with your username and all the systemctl commands.

---

### Part 1 Complete — Verify Everything

Run these checks to confirm your setup:

```bash
sudo systemctl status mangosd --no-pager | head -3
```

```bash
sudo systemctl status realmd --no-pager | head -3
```

```bash
mysql -u mangos -pmangos -e "SELECT a.id, a.username, aa.gmlevel FROM realmd.account a LEFT JOIN realmd.account_access aa ON a.id = aa.id;"
```

```bash
sudo cat /etc/sudoers.d/mangossuperui
```

You should see:

- Both services `active (running)`
- Your RA account with gmlevel 6
- The sudoers line with your username

If all checks pass, your SuperUI-Core server is ready for MangosSuperUI.

---

## Part 2: MangosSuperUI Deployment

These steps install MangosSuperUI itself and get the dashboard green.

---

### Step 9: Install Prerequisites

MangosSuperUI is an ASP.NET Core 8.0 application. You need the ASP.NET Core runtime (not the full SDK) to run a pre-built release. You also need `curl` and `unzip` for later steps.

**Install curl and unzip:**

```bash
sudo apt install curl unzip -y
```

**Add the Microsoft package repository:**

```bash
wget https://packages.microsoft.com/config/ubuntu/$(lsb_release -rs)/packages-microsoft-prod.deb -O packages-microsoft-prod.deb
sudo dpkg -i packages-microsoft-prod.deb
rm packages-microsoft-prod.deb
```

**Install the ASP.NET Core 8.0 runtime:**

```bash
sudo apt update
sudo apt install aspnetcore-runtime-8.0 -y
```

> If you want to build from source on the server instead of deploying a pre-built release, install `dotnet-sdk-8.0` instead. The SDK includes the runtime.

**Verify:**

```bash
dotnet --list-runtimes | grep AspNetCore
```

You should see a line containing `Microsoft.AspNetCore.App 8.0.x`.

---

### Step 10: Download and Install MangosSuperUI

There are two ways to get MangosSuperUI onto your server. Pick whichever suits you.

**First, create the install directory:**

```bash
sudo mkdir -p /opt/mangossuperui
```

> This creates the `/opt/mangossuperui` directory where MangosSuperUI will live. The `-p` flag means it won't error if the directory already exists.

#### Option A: Pre-Built Release (recommended)

Download the latest release ZIP from the GitHub releases page:

```bash
cd /tmp
wget https://github.com/Yafrovon/MangosSuperUI/releases/latest/download/MangosSuperUI-linux-x64.zip
```

Extract it to the install directory:

```bash
sudo unzip MangosSuperUI-linux-x64.zip -d /opt/mangossuperui
```

Set ownership to your user:

```bash
sudo chown -R YOUR_USERNAME:YOUR_USERNAME /opt/mangossuperui
```

#### Option B: Build from Source

Clone the repository and publish it yourself. This requires `dotnet-sdk-8.0` (not just the runtime).

```bash
cd /tmp
git clone https://github.com/Yafrovon/MangosSuperUI.git
cd MangosSuperUI
dotnet publish -c Release -o /tmp/mangossuperui-publish
```

Copy the published output to the install directory:

```bash
sudo cp -r /tmp/mangossuperui-publish/* /opt/mangossuperui/
sudo chown -R YOUR_USERNAME:YOUR_USERNAME /opt/mangossuperui
```

#### Verify the install:

```bash
ls /opt/mangossuperui/MangosSuperUI.dll
```

You should see the file listed. If not, check that you extracted/copied to the right directory.

---

### Step 11: Create the MangosSuperUI systemd Service

This creates a system service so MangosSuperUI starts automatically and can be managed with `systemctl`.

Replace `YOUR_USERNAME` with your OS username before pasting:

```bash
sudo tee /etc/systemd/system/mangossuperui.service > /dev/null << 'EOF'
[Unit]
Description=MangosSuperUI Web Admin
After=network.target mariadb.service

[Service]
Type=simple
User=YOUR_USERNAME
WorkingDirectory=/opt/mangossuperui
ExecStart=/usr/bin/dotnet /opt/mangossuperui/MangosSuperUI.dll
Restart=on-failure
RestartSec=5
Environment=ASPNETCORE_ENVIRONMENT=Production
Environment=DOTNET_PRINT_TELEMETRY_MESSAGE=false

[Install]
WantedBy=multi-user.target
EOF
```

**Enable the service (but do NOT start it yet):**

```bash
sudo systemctl daemon-reload
sudo systemctl enable mangossuperui
```

> We need to create the admin database and run the setup script before MangosSuperUI's first boot. Starting it now without a valid `server-config.json` and without the `vmangos_admin` database would produce errors on the dashboard.

---

### Step 12: Prepare the Admin Database

MangosSuperUI uses its own database called `vmangos_admin` for audit logs, config history, baseline snapshots, scheduled actions, and the durable bot combat-loadout queue. The setup script applies the base schema before the service starts; startup initialization then migrates core tables and creates feature-specific registries as needed. The application cannot grant its own permissions, so prepare the database access first.

> **If you followed Step 0 / SuperUI-Core's database instructions, the database and grant are already present.** The compiled core reads `vmangos_admin.lootifier_generated_items` at world-load, and the current `sql/superui/03_vmangos_admin_lootifier.sql` also pre-creates the bot combat-loadout queue. This step remains the canonical grant check for installations where the admin database is not present yet.

You must create the database and grant access **before MangosSuperUI starts for the first time:**

```bash
sudo mysql -e "CREATE DATABASE IF NOT EXISTS vmangos_admin; GRANT ALL PRIVILEGES ON vmangos_admin.* TO 'mangos'@'localhost'; FLUSH PRIVILEGES;"
```

> If your SuperUI-Core installation uses a different database username or host, adjust the command accordingly. For example, if your database user is `vmangos` instead of `mangos`:
> 
> ```bash
> sudo mysql -e "CREATE DATABASE IF NOT EXISTS vmangos_admin; GRANT ALL PRIVILEGES ON vmangos_admin.* TO 'vmangos'@'localhost'; FLUSH PRIVILEGES;"
> ```
> 
> The username and host must match what's in your `mangosd.conf` database connection lines (e.g. `WorldDatabase.Info = "127.0.0.1;3306;mangos;mangos;mangos"` — the third field is the username).

**Verify the database exists and the grant works:**

```bash
mysql -u mangos -pmangos -e "USE vmangos_admin; SELECT 'OK';"
```

You should see `OK`. If you get "Access denied", double-check the username and re-run the grant command.

> **What happens during setup and first boot:** Step 13 imports `/opt/mangossuperui/sql/vmangos_admin_schema.sql` idempotently before starting the service. It includes `bot_combat_loadout_queue` and its dispatch indexes. On startup, `DbInitializationService` creates any missing core admin tables and applies column migrations for upgrades. If the database is inaccessible, setup stops with the grant to check instead of leaving a partially configured installation.

---

### Step 13: Run the Setup Script

MangosSuperUI needs a `server-config.json` file that tells it how to connect to your databases, where your SuperUI-Core files are, and your RA credentials. Rather than filling this out manually, the setup script auto-discovers everything from your `mangosd.conf`.

The setup script is included in the published release. Run it directly:

```bash
sudo bash /opt/mangossuperui/Scripts/setup-mangossuperui.sh
```

If you installed an older package that does not contain `Scripts/`, download the current standalone script instead:

```bash
cd ~
wget https://github.com/Yafrovon/MangosSuperUI/releases/latest/download/setup-mangossuperui.sh
sudo bash ~/setup-mangossuperui.sh
```

The script will:

1. **Find your mangosd.conf** — searches the filesystem automatically. If multiple copies exist (e.g. one in `build/` and one in `run/etc/`), it asks you to pick.

2. **Read your database connections** — parses the `WorldDatabase.Info`, `CharacterDatabase.Info`, `LoginDatabase.Info`, and `LogsDatabase.Info` lines from `mangosd.conf`. These are in the format `host;port;user;password;database` and the script converts them to the connection string format MangosSuperUI expects. The `vmangos_admin` connection is derived automatically from the World DB credentials.

3. **Discover SuperUI-Core paths** — finds your binary directory (preferring `run/` paths over `build/` paths), config directory, DBC files, heightmap files, logs, and the fork's `src` directory when the checkout is present. All are derived from the binary location and the `DataDir` setting in `mangosd.conf`.

4. **Detect process names** — if mangosd and realmd are running, reads their process names from `/proc`. Otherwise falls back to the binary filenames.

5. **Ask for RA credentials** — this is the only thing the script cannot auto-discover. Enter the username and password you created in Part 1, Step 5.

6. **Test RA connectivity** — quick TCP check to confirm the RA port is reachable.

7. **Provision `vmangos_admin`** — imports the published `sql/vmangos_admin_schema.sql`, including the durable `bot_combat_loadout_queue` table and indexes.

8. **Generate `server-config.json`** — writes the config file to `/opt/mangossuperui/server-config.json` and shows you a summary of everything it discovered.

9. **Start MangosSuperUI and verify the queue schema** — starts or restarts the service, lets runtime migrations finish, then checks every required queue column and index.

10. **Install the privileged helper and regenerate the sudoers grant** — copies `superui-privileged.sh` to `/usr/local/lib/mangossuperui/` as `root:root` (deliberately *outside* the app directory, which the service user can write during a deploy), then rewrites `/etc/sudoers.d/mangossuperui` with the Step 8 lifecycle grants **plus** one grant for that helper. The file is validated with `visudo -c` before installation, so a bad file can never lock you out of `sudo`.

    This is what enables **Dashboard → raise descriptor limit**. Without it, SuperUI can still start and stop services (Step 8's grant), but cannot change `LimitNOFILE`, and the bot fleet stays capped near 990.

    The helper accepts only two verbs, on an allowlist of four units, with numeric range checks — it is the entire surface SuperUI can touch as root, and it never restarts anything.

**Example output from a successful run:**

```
Step 1: Locating mangosd.conf
  ✓ Found: /home/YOU/vmangos/run/etc/mangosd.conf

Step 2: Reading database connections from mangosd.conf
  ✓ World (mangos): mangos@127.0.0.1:3306/mangos
  ✓ Characters: mangos@127.0.0.1:3306/characters
  ✓ Realmd: mangos@127.0.0.1:3306/realmd
  ✓ Logs: mangos@127.0.0.1:3306/logs
  ✓ Admin: mangos@127.0.0.1:3306/vmangos_admin

Step 3: Discovering SuperUI-Core paths
  ✓ Config directory: /home/YOU/vmangos/run/etc
  ✓ Bin directory: /home/YOU/vmangos/run/bin
  ✓ mangosd binary: mangosd
  ✓ realmd binary: realmd
  → mangosd not running — using binary name as process name: mangosd
  → realmd not running — using binary name as process name: realmd
  ✓ DataDir: /home/YOU/vmangos/run/data
  ✓ DBC path: /home/YOU/vmangos/run/data/5875/dbc (158 .dbc files)
  ✓ Maps path: /home/YOU/vmangos/run/data/maps (2429 .map files)
  ✓ Log directory: /home/YOU/vmangos/run/bin
  ✓ SuperUI-Core source: /home/YOU/vmangos/src

Step 4: Remote Access (RA) configuration
  ✓ RA port: 3443
  ✓ RA host: 127.0.0.1 (local)

  Enter your RA credentials (the account you created in Part 1, Step 5):

  RA Username: superui
  RA Password:
  ✓ RA credentials set

Step 5: Testing RA connectivity
  ✓ RA port 3443 is open

Step 6: Verifying MangosSuperUI installation
  ✓ MangosSuperUI.dll found in /opt/mangossuperui

Step 7: Provisioning vmangos_admin schema
  ✓ Applied base schema: /opt/mangossuperui/sql/vmangos_admin_schema.sql

Step 8: Generating server-config.json

Configuration Summary

  Database Connections:
    Mangos:      Server=127.0.0.1;Port=3306;Database=mangos;User=mangos;Password=mangos;
    Characters:  Server=127.0.0.1;Port=3306;Database=characters;User=mangos;Password=mangos;
    Realmd:      Server=127.0.0.1;Port=3306;Database=realmd;User=mangos;Password=mangos;
    Logs:        Server=127.0.0.1;Port=3306;Database=logs;User=mangos;Password=mangos;
    Admin:       Server=127.0.0.1;Port=3306;Database=vmangos_admin;User=mangos;Password=mangos;

  SuperUI-Core Paths:
    Bin Dir:     /home/YOU/vmangos/run/bin
    Log Dir:     /home/YOU/vmangos/run/bin
    Config Dir:  /home/YOU/vmangos/run/etc
    Conf Path:   /home/YOU/vmangos/run/etc/mangosd.conf
    DBC Path:    /home/YOU/vmangos/run/data/5875/dbc
    Maps Path:   /home/YOU/vmangos/run/data/maps
    Source Path: /home/YOU/vmangos/src

  Process Names:
    mangosd:     mangosd
    realmd:      realmd

  Remote Access:
    Host:        127.0.0.1:3443
    Username:    superui
    Password:    ********

  ✓ Written to /opt/mangossuperui/server-config.json

Step 9: Starting MangosSuperUI
  ✓ MangosSuperUI started successfully
  ✓ Combat-loadout queue table and indexes verified

Setup Complete!

  Open your browser to http://192.168.50.2:5000
  The Dashboard should show green indicators for mangosd, realmd, RA, and all databases.

  If anything is red, check the Troubleshooting section of the Install Guide.
```

If you see all green checkmarks and the summary looks correct, you're done with configuration.

> **Config layering:** MangosSuperUI loads `appsettings.json` (safe defaults shipped with the release) first, then overlays `server-config.json` (your personal values) on top. `server-config.json` is `.gitignore`d and never committed. The setup script only writes `server-config.json` — it never modifies `appsettings.json`. You can also edit everything through the Settings page in the web UI, which writes back to `server-config.json`.

---

### Step 14: Verify the Dashboard

Open your browser and navigate to:

```
http://YOUR_SERVER_IP:5000
```

The Dashboard should show:

- **mangosd**: green (running)
- **realmd**: green (running)
- **RA**: green (connected)
- **All five databases**: green (reachable)
- **vmangos_admin**: initialized, including the durable combat-loadout queue
- **Players Online**, **Uptime**, and **Core Revision**: showing live data from the RA connection

If all indicators are green, your MangosSuperUI installation is fully operational.

#### Using the Diagnose Button

If anything is red or showing unexpected values, click the **Diagnose** button in the top-right corner of the Dashboard. This runs a comprehensive self-test that probes every subsystem and tells you specifically *why* something is broken — not just that it is. Each failed check includes a copy-pasteable fix command.

The Diagnose feature checks: configuration status, process detection (configured name vs actual `/proc/comm` name), RA connectivity (distinguishes "port closed" from "port open but auth failed"), mangosd.conf parsing (checks `Ra.Enable = 1`, and compares the RA account's gmlevel with the effective `Ra.MinLevel`), all database connections (with specific error codes), server paths with file counts, and static asset directories.

> **First-run auto-detect:** If all three indicators (mangosd, realmd, RA) are down on first load, the Dashboard auto-runs Diagnose and shows a setup banner.

> **If the Admin database shows red** with "Access denied for user 'mangos'@'localhost' to database 'vmangos_admin'", the database permissions from Step 12 didn't take effect. Re-run the grant command and restart MangosSuperUI:
> 
> ```bash
> sudo mysql -e "CREATE DATABASE IF NOT EXISTS vmangos_admin; GRANT ALL PRIVILEGES ON vmangos_admin.* TO 'mangos'@'localhost'; FLUSH PRIVILEGES;"
> sudo systemctl restart mangossuperui
> ```

---

### Step 15: Understanding the Settings Page (Reference)

The setup script generates `server-config.json` automatically, but you may want to adjust settings later. The Settings page (click **Settings** in the sidebar) lets you edit everything the setup script configured, plus a few additional options.

The page has six sections:

#### Database Connections

Connection strings for the five MangosSuperUI databases. Format: `Server=HOST;Port=PORT;Database=DBNAME;User=USER;Password=PASS;`

The setup script reads these from your `mangosd.conf` database lines (e.g. `WorldDatabase.Info = "127.0.0.1;3306;mangos;mangos;mangos"`) and converts them automatically.

#### Remote Access (RA)

TCP connection to mangosd's RA console. The setup script reads the port from `Ra.Port` in `mangosd.conf` and uses `127.0.0.1` as the host (assumes MangosSuperUI runs on the same machine as mangosd).

| Field        | What It Is                                                    |
| ------------ | ------------------------------------------------------------- |
| Host         | IP address of the machine running mangosd                     |
| Port         | RA port (default `3443`, read from `Ra.Port` in mangosd.conf) |
| Username     | The RA account created in Part 1, Step 5                      |
| Password     | The RA account password                                       |
| Timeout (ms) | How long to wait for RA command responses (default `5000`)    |

#### SuperUI-Core Paths & Processes

Where your SuperUI-Core installation lives on the filesystem. The setup script discovers all of these automatically.

| Field                     | Example                                  | What It's For                                                  |
| ------------------------- | ---------------------------------------- | -------------------------------------------------------------- |
| Bin Directory             | `/home/YOU/vmangos/run/bin`              | Location of the mangosd/realmd binaries                        |
| Log Directory             | `/home/YOU/vmangos/run/bin`              | Live Logs page reads `.log` files from here                    |
| Config Directory          | `/home/YOU/vmangos/run/etc`              | Directory containing `mangosd.conf`                            |
| World Server Process Name | `mangosd` or `mangosd-main`              | The process name as the OS sees it — used for status detection |
| Auth Server Process Name  | `realmd` or `realmd-main`                | Same as above, for the auth server                             |
| mangosd.conf Path         | `/home/YOU/vmangos/run/etc/mangosd.conf` | Full path — used by the Config Editor page                     |
| Server Logs Directory     | `/home/YOU/vmangos/run/bin`              | Used by the Live Logs page for real-time log tailing           |
| SuperUI-Core Source       | `/home/YOU/vmangos/src`                  | Source Map, source backups, and Circuit Board C++ line display |

> **Finding your process names:** If you need to check what your binaries register as, run this while the server is running:
> 
> ```bash
> cat /proc/$(pgrep -f mangosd)/comm
> ```
> 
> As of v1.1, MangosSuperUI auto-scans `/proc` as a 3-strategy fallback if the configured name doesn't match. But setting the correct name avoids the 30-second scan cache delay.

#### Circuit Board Source Code

Circuit Board shows the literal source lines behind a bot decision. It reads **two separate codebases**; neither one is contained in the pre-built `MangosSuperUI-linux-x64.zip` application package.

Open **Settings → Circuit Board Source Code** and configure both rows:

1. **MangosSuperUI (C#)** — use the project folder from the checkout that built the web app, or open the [matching MangosSuperUI release](https://github.com/Yafrovon/MangosSuperUI/releases), download its **Source code (zip)** asset, and upload that ZIP. It must contain `MangosSuperUI/MangosSuperUI.csproj` and `MangosSuperUI/BotLogic/`.
2. **SuperUI-Core (C++)** — use the `src` folder from the exact checkout that built the running `mangosd`. The setup script fills this path automatically when it can find that checkout. Otherwise, download the matching revision from the [SuperUI-Core repository](https://github.com/Yafrovon/SuperUI-Core) and upload the repository ZIP. It must contain `src/game/SuperUiContent/SuiBots/`.

Do **not** upload stock VMaNGOS for the second row; it does not contain the SuperUI-Core bot code. A path entered in Settings is a folder on the machine running MangosSuperUI. A ZIP upload comes from the computer running your browser and installs immediately. Path changes require **Save Settings**.

Use the same tags or commits that built the running programs. Circuit trace probes store file names and line numbers, so a different revision may be readable but highlight the wrong code.

#### DBC Data Files

Path to the extracted 1.12.1 DBC files on the server. The setup script derives this from the `DataDir` setting in `mangosd.conf` (typically `DataDir/5875/dbc`). These files are read directly from your SuperUI-Core data directory — they are NOT copied into the MangosSuperUI deployment.

After changing the path, click **Reload DBC** to re-parse the files. The status panel shows record counts for each parsed DBC file (ItemDisplayInfo, SpellIcon, SpellDuration, SpellCastTimes, SpellRange).

#### Maps Data (Heightmaps)

Path to the `.map` files generated by the SuperUI-Core map extractor. The setup script derives this from `DataDir/maps`. Used for terrain Z-coordinate resolution when placing game objects through the World Map page.

> Without this configured, game objects placed via the World Map will spawn at Z=0 (sea level). Everything else works fine.

#### Web Server (Kestrel)

The URL MangosSuperUI listens on. Default: `http://0.0.0.0:5000` (all network interfaces, port 5000). Change the port here if 5000 conflicts with something else.

> Changing the Kestrel listen URL requires a service restart to take effect: `sudo systemctl restart mangossuperui`

> ⚠️ **Settings Save and Restart:** Most settings (DB connections, RA credentials) apply immediately. However, **path settings** used by services like PatchBuilderService (ClientM2Path, ClientDataPath, PatchOutputPath) may not hot-reload reliably on Linux. If you change path settings and things aren't working, restart: `sudo systemctl restart mangossuperui`

#### Spell Creator & World Viewer Paths (Optional)

These paths are only needed if you use the Spell Creator or 3D World Viewer features. Configure them in Settings after completing Part 4.

| Field                  | Example                               | What It's For                                                             |
| ---------------------- | ------------------------------------- | ------------------------------------------------------------------------- |
| Pre-extracted M2 Files | `/home/YOU/wowclient/m2`              | Spell particle M2 models for the Spell Creator                            |
| Client Data Directory  | `/home/YOU/wowclient/Data`            | WoW 1.12.1 MPQ archives for WorldViewer terrain/WMO rendering             |
| Patch Output Directory | `/opt/mangossuperui/wwwroot/patches`  | Where patch-3.MPQ (Spell Creator) and patch-Z.MPQ (WorldViewer) are built |
| Vanilla BLP Directory  | `/home/YOU/wowclient/rawblps/m2_blps` | Extracted vanilla BLP headers for texture format matching                 |
| Spell Creator Data     | `/opt/mangossuperui/data`             | Contains `m2_texture_graph.json` and `blp_to_m2_reverse.json`             |

---

### Step 16: Game Assets — Served On Demand from the Client MPQs

MangosSuperUI does **not** require any pre-extracted assets. Icons, 3D models (items, game objects), and minimap tiles are all read directly from the WoW 1.12.1 client's MPQ archives at request time:

| Asset                 | Source                              | Served Via                                                   |
| --------------------- | ----------------------------------- | ------------------------------------------------------------ |
| Item & spell icons    | `Interface\Icons\*.blp` in the MPQs | `/Icon/Get` (decoded to PNG in memory)                       |
| Item 3D models        | M2 + BLP from the MPQs              | Generated GLB, cached in `wwwroot/item_models/`              |
| Game object 3D models | M2/WMO + BLP from the MPQs          | Generated GLB, cached in `wwwroot/models/`                   |
| Minimap tiles         | `textures\Minimap\` in the MPQs     | `/WorldMap/Tile` (decoded PNG, cached in `wwwroot/minimap/`) |

The only requirement is **Vmangos:ClientDataPath** pointing at the client's `Data/` directory (see Part 3). The `wwwroot` caches are created and version-swept automatically — never populate them by hand.

#### What works without the client data?

MangosSuperUI is fully functional without a configured client Data directory — you just won't see icons, 3D previews, or minimap imagery. All database operations, RA commands, server management, loot editing, and every other feature works regardless. The Dashboard diagnostics will tell you exactly what's missing.

---

### Step 17: Deploy Script (Optional)

If you develop on a separate machine (e.g. Windows with Visual Studio) and deploy to your Linux server, a simple deploy script saves time. Create this on your Linux server:

```bash
nano ~/deploy-ui.sh
```

Paste:

```bash
#!/bin/bash
echo "Stopping MangosSuperUI..."
sudo systemctl stop mangossuperui

echo "Copying files from staging..."
cp -r /tmp/mangossuperui-deploy/* /opt/mangossuperui/

echo "Starting MangosSuperUI..."
sudo systemctl start mangossuperui

echo "Done. Checking status..."
sleep 2
sudo systemctl status mangossuperui --no-pager | head -5
```

```bash
chmod +x ~/deploy-ui.sh
```

**Usage from your development machine (Windows PowerShell):**

```powershell
# After publishing in Visual Studio (Release → Publish)
scp -r bin/Release/net8.0/publish/* YOUR_USERNAME@YOUR_SERVER_IP:/tmp/mangossuperui-deploy/
```

**Then SSH into the server:**

```bash
~/deploy-ui.sh
```

> The staging directory `/tmp/mangossuperui-deploy/` is a safe landing zone — you copy files there first, then the script stops the service, copies them to the install directory, and restarts. This avoids any issues with overwriting files while the app is running.

---

### Part 2 Complete — Verify Everything

Run these final checks:

```bash
sudo systemctl status mangossuperui --no-pager | head -3
```

Open the Dashboard in your browser at `http://YOUR_SERVER_IP:5000` and confirm:

- mangosd: green (running)
- realmd: green (running)
- RA: green (connected)
- All five databases: green (reachable)
- vmangos_admin: initialized, including the durable combat-loadout queue
- Players Online / Uptime / Core Revision: showing live data

If all indicators are green, your MangosSuperUI installation is complete.

---

## Part 3: Client Game Data (No Extraction Needed)

MangosSuperUI reads all game assets — icons, 3D models, and minimap tiles — **directly from the WoW 1.12.1 client's MPQ archives, on demand**. There is no extraction step and no asset sync. The standalone MangosSuperUI Extractor tool is retired.

### Step 18: Point MangosSuperUI at the Client Data Directory

1. Place a complete WoW 1.12.1 client on the server (or make its `Data/` directory reachable from the server).
2. In **Settings → Client Data Path**, set the path to the client's `Data/` directory (the folder containing the `*.MPQ` archives), e.g. `/home/YOU/wowclient/Data`.
3. Restart MangosSuperUI.

### Step 19: Verify

Open the **Dashboard → Diagnostics** panel:

- **Client Data Path (MPQ)** — should be green and report the number of mounted archives.
- **Icon Loader (on-demand)** — should be green (the server test-decodes an icon straight from the MPQs).

**Spot-check in the browser:**

- **Icons:** Open the Items page, search for any item — icons should appear next to item names.
- **Game Object models:** Open the Game Objects page, click any object — the 3D model generates on first view.
- **Item models:** Open the Items page, click an item with a weapon/armor model — same.
- **Minimap:** Open the World Map page — tiles decode from the MPQs as the map loads.

Generated models and tiles are cached under `wwwroot/` after first request, so repeat views are instant. The caches are versioned and swept automatically — you never need to manage them.

---

## Troubleshooting

### RA authentication always fails

- **Most common cause:** the RA account's gmlevel is below the RA minimum. The minimum is `Ra.MinLevel`, or 6 (administrator) when that key is absent. The default config's `Ra.MinAccountLevel` is never read. Raise the account with `.account set gmlevel NAME 6` in the mangosd console, or set `Ra.MinLevel` deliberately and restart mangosd.
- **Second most common cause:** Account was created via raw SQL INSERT instead of `.account create` in the mangosd console. The SRP6 password hash is not generated by SQL — delete the account and recreate it through the console.

### mangosd starts then immediately stops as a systemd service

- The service file needs `StandardInput=tty-force` and `TTYPath=/dev/tty20`. Without this, mangosd receives EOF on stdin and interprets it as a shutdown command.

### mangosd terminates during startup at "[PlayerBotMgr] Loading Bots ..."

- The `playerbot` table is missing the columns the core selects (`race, class, level, map, position_x, position_y, position_z, name`). Apply the SuperUI-Core `playerbot` fix (see [Step 0](#step-0-superui-core-database-prerequisites-required) → SuperUI-Core `INSTALL.md`) and restart mangosd.

### mangosd exits with "[1146] Table 'vmangos_admin.lootifier_generated_items' doesn't exist" / "Your database structure is not up to date"

- The compiled core reads `vmangos_admin.lootifier_generated_items` while loading quest reward variants, but the `vmangos_admin` database/schema hasn't been created yet. This happens on a fresh install because the web app that normally creates `vmangos_admin` hasn't run yet. Create it now via the SuperUI-Core steps (see [Step 0](#step-0-superui-core-database-prerequisites-required) → SuperUI-Core `INSTALL.md`), then restart mangosd. Do **not** wait for Part 2 — the core needs this table before Part 2 ever runs.

### "Connection refused" on telnet to port 3443

- mangosd may still be loading (takes 10-15 seconds). Wait and try again.
- Check that `Ra.Enable = 1` is set in mangosd.conf.
- Check that mangosd is actually running: `sudo systemctl status mangosd`

### Terminal looks garbled after exiting screen

- This is normal. Close your terminal window and reconnect via SSH.

### MangosSuperUI won't start / port 5000 connection refused

- Check the service status: `sudo systemctl status mangossuperui --no-pager`
- Check the journal for errors: `sudo journalctl -u mangossuperui --no-pager -n 50`
- If you see `Unable to bind to address`, something else is using port 5000. Change the Kestrel listen URL in Settings or in `appsettings.json` directly and restart.
- If you see DBC-related errors on first start, verify your DBC path is correct in Settings. The app will still start without DBC files — those errors are warnings, not fatal.

### MangosSuperUI crashes on startup after running the setup script

- The setup script may have written invalid values into `server-config.json`. Check the file: `cat /opt/mangossuperui/server-config.json`
- If the connection string values contain warning messages instead of actual connection strings (e.g. "not found in mangosd.conf"), the script failed to parse your `mangosd.conf`. Delete the config and try again: `sudo rm /opt/mangossuperui/server-config.json && sudo systemctl restart mangossuperui`
- You can also configure everything manually through the Settings page in the web interface instead of using the setup script.

### Dashboard shows "Access denied" for vmangos_admin database

- The SuperUI-Core database user does not have permission to access the `vmangos_admin` database. Run the grant command from Step 12:
  
  ```bash
  sudo mysql -e "CREATE DATABASE IF NOT EXISTS vmangos_admin; GRANT ALL PRIVILEGES ON vmangos_admin.* TO 'mangos'@'localhost'; FLUSH PRIVILEGES;"
  ```
- If your database user is not `mangos`, replace it in the command above. Check your `mangosd.conf` — the username is the third field in the database connection lines (e.g. `WorldDatabase.Info = "127.0.0.1;3306;mangos;mangos;mangos"`).
- After granting permissions, restart MangosSuperUI: `sudo systemctl restart mangossuperui`

### Dashboard shows databases as red/unreachable

- Verify MariaDB/MySQL is running: `sudo systemctl status mariadb` or `sudo systemctl status mysql`
- Verify the connection strings in Settings match your database server address, port, username, and password.
- If MangosSuperUI is on a different machine than the database, ensure the database user has remote access privileges.

### Dashboard shows RA as red but databases are green

- mangosd may not be running. Check: `sudo systemctl status mangosd`
- The RA username or password in Settings may be wrong. Double-check against what you created in Step 5.
- If mangosd is running but RA still won't connect, verify `Ra.Enable = 1` in `mangosd.conf` and that the RA account's gmlevel is at least `Ra.MinLevel` (6 by default), then restart mangosd.

### DBC Reload shows zero records

- The DBC path in Settings is wrong or the directory is empty. Verify the path contains `.dbc` files: `ls YOUR_DBC_PATH/*.dbc | head`
- The DBC files must be the 1.12.1 (build 5875) versions. Other client versions will fail to parse or show incorrect data.

### Settings changes don't take effect

- Most settings apply immediately after clicking Save (database connections, RA credentials, paths). The **Kestrel listen URL** is the exception — changing the port requires a full service restart: `sudo systemctl restart mangossuperui`

### World Map shows no Z-resolution / objects spawn at sea level

- Verify the Maps Data path is set correctly in Settings and points to a directory containing `.map` files: `ls YOUR_MAPS_PATH/*.map | head`
- If the minimap tiles display but Z-resolution doesn't work, check the minimap folder names have proper casing (e.g. `Azeroth/`, `Kalimdor/`, not `azeroth/`, `kalimdor/`). The HeightMapService matches these folder names against the map data. If your folders are lowercase, rename them to match the original WoW map names:
  
  ```bash
  cd /opt/mangossuperui/wwwroot/minimap
  mv azeroth Azeroth
  mv kalimdor Kalimdor
  # ... etc. for each map directory
  ```
  
  This is typically caused by using an older version of the MangosSuperUI Extractor that lowercased folder names. Re-extracting with the current version will produce the correct casing.

### Setup script finds wrong binary directory (build/ instead of run/)

- The script prefers paths containing `/run/` over `/build/`, but if your directory structure is unusual it may pick the wrong one. Check the Configuration Summary output. If the Bin Dir points to a `build/` path, you can either re-run the script and adjust `server-config.json` manually afterwards, or edit the config through the Settings page in the web interface.

### Dashboard shows processes as "Offline" but they're clearly running

- The configured process name doesn't match what the OS reports. The binary on disk may be `mangosd` but `/proc/PID/comm` reports `mangosd-main`. MangosSuperUI v1.1+ auto-scans `/proc` as a fallback, but you can also fix it in Settings. Discovery command: `cat /proc/$(pgrep -f mangosd)/comm`. The Dashboard Diagnose button detects this automatically.

### Spell Creator says "M2 NOT FOUND" or crashes with empty path

- The Spell Creator paths (ClientM2Path, PatchOutputPath) are empty or not loaded. Check `http://YOUR_SERVER_IP:5000/Settings/Current` — if the paths show as empty strings, they weren't saved or the app wasn't restarted after saving. Fix: verify paths in Settings, click Save, then `sudo systemctl restart mangossuperui`.

---

## Part 4: Spell Creator & World Viewer Assets (Optional)

These steps are only needed if you use the Spell Creator (custom spell visual effects) or the 3D World Viewer (terrain rendering from client MPQs).

---

### Step 21: Copy WoW Client Data to the Server

The World Viewer reads terrain, WMO buildings, and doodad models directly from the WoW 1.12.1 client's MPQ archives. The Spell Creator reads M2 particle files from the same source as a fallback.

**From Windows PowerShell:**

```powershell
scp -r "C:\path\to\WoW\Data" YOUR_USERNAME@YOUR_SERVER_IP:/home/YOUR_USERNAME/wowclient/Data
```

Then set `Vmangos:ClientDataPath` in Settings to `/home/YOUR_USERNAME/wowclient/Data`.

---

### Step 22: Extract Spell M2 Files

The Spell Creator needs pre-extracted M2 particle effect files. These are extracted on the Linux server using a python script with the `mpyq` library.

```bash
pip3 install --user mpyq --break-system-packages
```

```bash
python3 << 'PYEOF'
import mpyq, os

m2_dir = os.path.expanduser('~/wowclient/m2')
data_dir = os.path.expanduser('~/wowclient/Data')

for mpq_name in ['model.MPQ', 'patch.MPQ', 'patch-2.MPQ']:
    mpq_path = os.path.join(data_dir, mpq_name)
    if not os.path.exists(mpq_path):
        print(f"SKIP: {mpq_name} not found")
        continue
    archive = mpyq.MPQArchive(mpq_path)
    listfile = archive.read_file('(listfile)')
    if not listfile:
        print(f"SKIP: {mpq_name} has no listfile")
        continue
    lines = listfile.decode('utf-8', errors='replace').split('\r\n')
    targets = [l for l in lines if l.lower().startswith(('spells\\', 'particles\\'))
               and (l.lower().endswith('.m2') or l.lower().endswith('.blp'))]
    print(f"{mpq_name}: {len(targets)} spell/particle files")
    ok = 0
    for t in targets:
        data = archive.read_file(t)
        if data:
            rel = t.replace('\\', '/')
            out = os.path.join(m2_dir, rel)
            os.makedirs(os.path.dirname(out), exist_ok=True)
            with open(out, 'wb') as f:
                f.write(data)
            ok += 1
    print(f"  Extracted {ok}/{len(targets)}")

total = sum(1 for r, d, fs in os.walk(m2_dir) for f in fs)
print(f"\nTotal files in {m2_dir}: {total}")
PYEOF
```

Then set `Vmangos:ClientM2Path` in Settings to `~/wowclient/m2` (use the full path).

> ⚠️ **After setting paths in Settings, restart MangosSuperUI:** `sudo systemctl restart mangossuperui`. Path settings used by PatchBuilderService don't always hot-reload on Linux.

---

### Step 23: Extract Vanilla BLPs

The Spell Creator's texture pipeline uses vanilla BLP headers to match output dimensions and compression format. Without these, custom textures default to 512×512 DXT3 which can cause visual artifacts.

```bash
python3 << 'PYEOF'
import mpyq, os

blp_dir = os.path.expanduser('~/wowclient/rawblps/m2_blps')
data_dir = os.path.expanduser('~/wowclient/Data')
os.makedirs(blp_dir, exist_ok=True)

for mpq_name in ['texture.MPQ', 'model.MPQ', 'patch.MPQ', 'patch-2.MPQ']:
    mpq_path = os.path.join(data_dir, mpq_name)
    if not os.path.exists(mpq_path):
        print(f"SKIP: {mpq_name} not found")
        continue
    archive = mpyq.MPQArchive(mpq_path)
    listfile = archive.read_file('(listfile)')
    if not listfile:
        print(f"SKIP: {mpq_name} has no listfile")
        continue
    lines = listfile.decode('utf-8', errors='replace').split('\r\n')
    blp_targets = [l for l in lines if l.lower().endswith('.blp') and
                   any(l.lower().startswith(p) for p in ('spells\\', 'particles\\', 'item\\objectcomponents\\'))]
    print(f"{mpq_name}: {len(blp_targets)} BLP files")
    ok = 0
    for t in blp_targets:
        data = archive.read_file(t)
        if data:
            fname = os.path.basename(t).lower()
            with open(os.path.join(blp_dir, fname), 'wb') as f:
                f.write(data)
            ok += 1
    print(f"  Extracted {ok}/{len(blp_targets)}")

total = len([f for f in os.listdir(blp_dir) if f.endswith('.blp')])
print(f"\nTotal BLPs in {blp_dir}: {total}")
PYEOF
```

Expected: ~2,900 BLP files. Then set `SpellCreator:RawBlpPath` in Settings and restart.

---

## Part 5: Validation Script (Optional)

A comprehensive validation script is included in the repository at `Scripts/validate-mangossuperui.sh`. It audits your entire installation — checks all paths and connections, validates file counts, detects missing assets, and reports exactly what needs attention.

```bash
sudo bash Scripts/validate-mangossuperui.sh
```

Requires `jq` (`sudo apt install jq`). If Client Data is available and M2/BLP files are missing, the script can auto-extract them using the same python `mpyq` scripts from Part 4.
