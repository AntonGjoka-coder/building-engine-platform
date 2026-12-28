# Platform service

Part of the [Building Intelligence Engine](https://github.com/AntonGjoka-coder/building-intelligence-engine), which runs every service together (Docker Compose, the
end-to-end tests and the shared contracts). This repository builds, tests and ships this one service on its own.

The builder's materials are kept with the plan: a wall's layers (`build`, left face to right, adding up to its thickness)
and an opening's `material` go with `PUT /api/v1/plans/{id}/walls`; each room's floor and ceiling layers with
`PUT /api/v1/plans/{id}/room-builds`, answered as `roomBuilds`. Later edits keep them; a new scale reads the plan from the
start and drops them with the other edits.

A plan can also be a picture (JPEG or PNG): `POST /api/v1/plans` then takes `areaM2` or `widthM` instead of `scale`, and the
Documents service traces its walls and draws them at 1:100.

## Companies service

`src/BuildingEngine.Companies` is the business side: construction companies with their users and roles, projects, price
catalog, construction cost, sale prices, the public page of each company and what its clients ask. **It is the only service
the web may reach.** The editor's `/api/v1/plans` calls go through it too: it checks who is asking and that the plan is of
their project, then passes them on to the Platform, which has no sign-in of its own.

- A project goes `plan` → `review` → `costing` → `pricing` → `published`. The plan can be edited only in the first; the
  cost is kept as it was when it was approved.
- A catalog item says what of the building it is counted from (`basis`, `match`) and how much goes on one (`norm`). Prices
  and structural norms are never assumed: what is missing is listed, and the cost cannot be approved without it.
- An item with a `shape` is an object of the company's own, to put on plans: size, height above the floor, what it is fixed
  to. It is drawn as the type it matches; `PUT /catalog/{id}/model` gives it a GLB instead (15 MB, one file, uncompressed).
  Fixtures on plans carry its id as `objectId`, so the cost takes that item and clients see that model.
- The catalog's symbols (`BOJ`) are sent with each plan, so the reading knows what they stand for. Naming an unknown drawing
  is remembered for the company's later plans.
- Materials are bought in whole packs (`pack`) from a `supplier`; work is not on the shopping list. On top of them come a
  project's overhead, reserve and VAT (18 % until changed; catalog prices are without it). Cost and shopping list come as
  PDF and Excel.
- A buyer's package puts better items in place of standard ones; its price is the difference plus the company's markup.
- Photos belong to a building, to some of its apartments, or to a person's ad. The browser sends each twice, large and
  small; the server takes JPEG, PNG and WebP by their content. Clients get only those of what is published.
- A client asks to `reserve` or `buy` a free apartment. It stays free until the company confirms; then it is reserved, with
  the buyer and a last day. Nothing is paid here.
- A person without a company registers with `person: true` and gets up to 10 ads (`/ads`, `/public/ads`), out at once. The
  contact is only on the ad's own page, not in the list.
- `GET /public/apartments` lists the published apartments of all companies. A buyer's name is never in what clients get.
- A client's request holds the changed layout; the team answers each change `yes`, `ask` or `no` with a price, and the
  client can accept once none is left at `ask`.
- Sold apartments show on the building, not inside. A client may change only walls that are wholly inside the apartment.
- No e-mail is sent: invitations and a client's request are opened with a link the page shows once.

Settings: `ConnectionStrings:Companies`, `Services:PlatformUrl`, `Services:BuildingUrl`, `Uploads:MaxBytes`, `RateLimits`.

## Run

```bash
dotnet test BuildingEngine.Platform.slnx
dotnet run --project src/BuildingEngine.Platform   # http://localhost:5100
dotnet run --project src/BuildingEngine.Companies  # http://localhost:5110
docker build -t building-engine-platform .
docker build -f Dockerfile.companies -t building-engine-companies .
```

The tests need PostgreSQL: set `ENGINE_TEST_DB` to a server connection string (see the test project's `TestDatabase.cs`).

