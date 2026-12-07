# No More 2 PM Rush — Factory Clubhouse Intranet Booking (.NET)

An **ASP.NET Core (.NET 10)** web app built to replace a 2-hour daily Google Form rush (`14:00–16:00`) and `17:00` manual email list with a real-time **Factory Intranet Booking System** for shared clubhouse spaces (**Fitness**, **Badminton**, and **Japanese Restaurant**).

> **Interactive visual story:** Read the full Pixel Jimmy & Katie walkthrough on my portfolio:  
> [No More 2 PM Rush — Factory Stories Ep. 02](https://bnred023-commits.github.io/katie_/stories/no-more-2pm-rush)

*(Note: All employee accounts, facility capacities, and sample bookings are fictionalized for public demo.)*

---

## Why I Built This

Google Forms hit four hard limits on the factory floor:
1. **Public Internet Access:** Forwarded links let off-site users take seats from on-site workers.
2. **2-Hour Rush & Overbooking:** Opening forms only from `14:00–16:00` locked out busy/night-shift staff, and rush clicks still overbooked because Add-ons run *after* submission.
3. **Write-Only Form:** Staff could not self-cancel, and 30-minute door no-shows / walk-ins had to be counted by hand.
4. **No Built-In Roles:** Everything sat in one Google Sheet with no separation between `Employee` and `Admin`.

---

## Key Engineering Highlights

- **On-Site Subnet Guard (`Middleware/FactorySubnetMiddleware.cs`):** Enforces configurable factory LAN/Wi-Fi CIDR ranges and returns `403 Forbidden` to off-site requests.
- **Dual-Mode Auth (`Services/MicrosoftSsoService.cs`):** Supports **Microsoft Entra ID SSO** (OpenID Connect Authorization Code flow + official JWKS `id_token` validation) in production, with a 1-click **Local Demo** fallback (`PasswordHasher` + HttpOnly Cookie Auth) so reviewers can run locally without an Azure tenant.
- **Zero Overbooking (`Services/BookingService.cs`):** Allows 24/7 real-time booking up to **2 days ahead** (Today, Tomorrow, Day +2) inside a **`Serializable` database transaction** so simultaneous clicks on the last seat never exceed capacity.
- **30-Minute Check-In Grace & Walk-In Registration:** Automatically releases unclaimed `Confirmed` seats as `NoShow` 30 minutes after session start (`Asia/Bangkok` time) and lets Admin (Jimmy) register door walk-ins straight into open spots.
- **2 Clear Roles:** `Employee` (book, view live seats, self-cancel) and `Admin` (check-in arrivals, register walk-ins, open/close rooms, adjust seat quotas, schedule maintenance closures).

---

## Project Structure

```text
no-more-2pm-rush/
├─ Program.cs                           # ASP.NET Core (.NET 8) Minimal API + Cookie Auth wiring
├─ Models/Entities.cs                   # AppUser, Facility, TimeSlot, FacilityClosure, Booking, Settings
├─ Data/BookingDbContext.cs             # EF Core SQLite/SQL Server context + demo auto-seed
├─ Middleware/FactorySubnetMiddleware.cs # Factory Wi-Fi / LAN CIDR guard (403 off-site)
├─ Services/
│  ├─ MicrosoftSsoService.cs            # Microsoft Entra ID OIDC Auth Code + JWKS validation
│  ├─ BookingService.cs                 # 2-day booking, Serializable lock, 30-min No-Show & Walk-in
│  └─ ClockService.cs                   # Asia/Bangkok clock + demo time override
├─ wwwroot/index.html                   # Mobile-first intranet UI (Employee & Admin views)
├─ appsettings.json                     # Local demo config (1-command run)
└─ appsettings.example.json             # Production template (Microsoft SSO + factory CIDR)
```

---

## Quick Start (1-Command Local Demo)

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet run
```

Open the URL printed in the terminal (e.g. `http://localhost:5xxx`) to try:
1. **1-click sign-in** as `Employee (EMP101)` or `Admin · Jimmy (ADMIN01)` (password `demo1234`).
2. **Test Off-Site 403** button in the top bar to see `FactorySubnetMiddleware` block off-site access.
3. **Demo Clock (`06:10` → `06:35`)** to watch today's unclaimed Fitness morning booking auto-release after 30 minutes as `NoShow`, then register a door **Walk-in** as Jimmy!

### Enabling Microsoft Entra ID SSO (Production)

1. Register an app in Microsoft Entra ID with Redirect URI `https://<your-intranet-host>/api/auth/microsoft/callback`.
2. Copy `appsettings.example.json` to `appsettings.Production.json` (or set environment variables).
3. Set `"Auth:Mode": "MicrosoftSso"`, fill in `TenantId`, `ClientId`, `ClientSecret`, `AdminEmails`, and your factory `AllowedCidrs`.

---

## License

Released under the [MIT License](LICENSE).

## Author

Built by **Katesudarad Saikate (Katie)** — [Portfolio](https://bnred023-commits.github.io/katie_/)
