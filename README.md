# Readable

This project will allow uploading PDF files to Azure Blob Storage. We'll then queue up processing and use Adobe PDF Services to grade the file for accessibility, auto-tag them, use AI to generate summaries/titles/images alt, etc, score again, and store the results back in a database for reporting.

## Architecture

- **Backend**: .NET 10 Web API with ASP.NET Core
- **Frontend**: React 19 with Vite, TypeScript, and TanStack Router/Query/Table
- **Authentication**: OIDC with Microsoft Entra ID (Azure AD)
- **Styling**: Tailwind CSS
- **Development**: Hot reload for both frontend and backend
- **Diagrams**: See `docs/architecture.md`

## Quick Start

Use the .NET SDK specified in [global.json](global.json). Its `latestPatch`
policy accepts the pinned version or a later patch in the same feature band,
but not another feature band or major version. The Web API, ingest
Function, OpenDataLoader worker, tests, and command-line runners target
`net10.0`. Local Function development also requires Azure Functions Core
Tools v4 with .NET 10 support.

1. **Clone the repository**

   ```bash
   git clone https://github.com/ucdavis/readable
   cd readable
   ```

2. **Open In DevContainer**

   - Open the project folder in Visual Studio Code.
   - Click the prompt to open in container (or manually select from the command palette).

_Using the DevContainer is optional, but it will get you the right version of dotnet + node, plus install all dependencies and setup a local SQL instance for you_
_The DevContainer also includes Azure Functions Core Tools v4 so you can run functions locally (`func`). See https://learn.microsoft.com/en-us/azure/azure-functions/functions-run-local._

3. **Start the application**

   ```bash
   npm start
   ```

   This command automatically installs dependencies (if needed) and starts both the .NET backend and Vite frontend with hot reload enabled.

   _Optional: If dependencies change, you can manually reinstall with `npm install && cd client && npm install && cd ..` but you shouldn't have to, the `npm start` should handle it._

4. **Access the application**

The application will auto launch in your browser (to http://localhost:5175).

If you want to access endpoints individually, you can do so at the following URLs:

- Frontend: http://localhost:5175
- Backend API: http://localhost:5166 (nothing to see, but /api/\* has the direct API endpoints)
- API Documentation (Swagger): http://localhost:5166/swagger/index.html
- Health check: http://localhost:5166/health

## PDF Processing (Ingest + Remediation)

At a high level, PDFs flow through:

1. Upload to Blob Storage
2. Queue/background processing (ingest worker)
3. Accessibility evaluation + (optional) auto-tagging via Adobe PDF Services
4. Remediation pass (metadata + tag-tree fixes)
5. Persist results for reporting

### What remediation currently does

- **PDF title**: extracts text from the first pages and writes a descriptive title into PDF metadata. If there isn't enough text, the existing title is kept (or a placeholder is used when missing).
- **Alt text (tagged PDFs only)**: fills missing `Alt` text for tagged `Figure` elements, using AI when configured and a fallback otherwise. (Optional) link `Alt` generation is off by default; enable with `INGEST_GENERATE_LINK_ALT_TEXT=true`.

#### Images outside Figure tags and composite figures

Images inside paragraphs can be meaningful illustrations or redundant text effects.
Remediation classifies each supported image occurrence using its isolated raster,
rendered page region, overlapping extractable text, and surrounding text. The existing
tag alone does not determine its purpose. A valid meaningful classification at or
above the confidence cutoff creates a Figure with a usable returned description.
A valid decorative classification at any confidence, or a valid meaningful
classification below the cutoff, marks only that image draw as Artifact.
Model errors, malformed responses, unavailable rendering and unsafe mappings leave
the original image semantics unchanged by this pass.

Splitting a paragraph preserves its text, drawing operations and content order, and
registers new content references in the structure parent tree. Existing Figure,
Formula, Link and annotation semantics, explicit Alt/ActualText, and artifacts are
protected, including images claimed through object references. This pass currently
handles page-level image XObject draws inside a single marked-content sequence on
unrotated, zero-origin pages with matching media and crop boxes. Inline images,
images inside Form XObjects, nested marked-content
sequences and ambiguous structure associations are left for existing remediation
or manual review.

For composite figures with an existing usable description, vector-only leaf Figure
components without their own Alt/ActualText become Span tags. Raster images, text
components and children described in structure or marked-content properties retain
their roles.
Components with Form draws, nested marked content, repeated MCIDs or ambiguous
ownership also retain their roles. Pages with Pattern resources or potentially active
soft masks retain all component Figure roles.

- `INGEST_IMAGE_CLASSIFICATION_TIMEOUT_SECONDS` (default `30`, minimum `1`; also `Ingest:ImageClassificationTimeoutSeconds`): bounds each image-purpose call. Timeouts preserve the original image. Calls use `INGEST_OPENAI_MAX_CONCURRENCY` (default `4`, clamped to `1`–`8`), with results applied in page draw order. Page text is parsed once for all candidate regions.
- `INGEST_CLASSIFY_IMAGES_OUTSIDE_FIGURES` (default `true`): disable to roll back image-purpose classification. Composite-figure normalization still runs.
- `INGEST_IMAGE_MEANINGFUL_CONFIDENCE_THRESHOLD` (default `0.80`, range `(0, 1]`): minimum confidence for a separate description.

The corresponding configuration keys are `Ingest:ClassifyImagesOutsideFigures` and
`Ingest:ImageMeaningfulConfidenceThreshold`; these take precedence over the
`INGEST_` variables. Invalid thresholds reject processor initialization, even when
classification is disabled. Classification uses `OPENAI_ALT_TEXT_MODEL`.
Sample providers do not classify images. Decisions and preservation failures are logged.

See the [image-purpose regression instructions](tests/server.tests/Integration/README.md#image-purpose-and-composite-figure-regression)
for offline coverage and live-document verification.

#### Table discovery

Table remediation scans the full document tag tree, including tables after long
runs of tagged content. Discovery uses an iterative traversal with object-identity
tracking to stop cycles and avoid processing repeated references twice. It has no
fixed document-wide visit cutoff. Cancellation and the existing limits within
individual table operations remain in place.

#### Form annotation alt text

ODL 2.5.7 can add `/Alt` text of exactly `Annotation` to a `/Form` tag,
causing Adobe's `Alternate Text / Hides annotation` check to fail. For tagged
PDFs, remediation removes that placeholder only when the tag has no
`/ActualText` and its sole child is an `/OBJR` referencing a `/Widget` with a
nonblank `/TU` field description. The description can come from the widget or
its field parent chain; a blank or invalid `/TU` stops the search.

This cleanup preserves custom alt text, links, figures, tags with multiple or
nested children, and tags with `/ActualText`. It does not change field values,
appearance streams, widgets, annotations, or structure associations, and it
does not generate field descriptions with AI. PDFs outside these guards may
still need manual remediation.

See the [form annotation regression instructions](tests/server.tests/Integration/README.md#form-annotation-alt-text-regression)
for offline coverage and the opt-in Adobe check.

### Database configuration

The backend requires a SQL Server connection string. By default `appsettings.Development.json` has a connection string configured for the local SQL Server instance.

When you want to specify your own DB connection, provide it by setting the `DB_CONNECTION` environment variable (for example in a `.env` file) or by updating `ConnectionStrings:DefaultConnection` in `appsettings.*.json` (`.env` is recommended)

### AI configuration (optional)

AI-backed remediation is enabled when `OPENAI_API_KEY` is set. If it is not set, the app uses local “sample” implementations (useful for development/tests).

- `OPENAI_API_KEY`: enables OpenAI-backed services
- `OPENAI_ALT_TEXT_MODEL` selects the model for alt text and image-purpose classification.
- `OPENAI_PDF_TITLE_MODEL` selects the model for document titles.
- `OPENAI_PDF_TABLE_CLASSIFICATION_MODEL` selects the model for table classification.
- `OPENAI_PDF_CHARACTER_ENCODING_MODEL` selects the model for character encoding repair.

Each model setting defaults to `gpt-6-luna` when omitted.

### Observability (OpenTelemetry / OTLP)

The Web API and the `function_ingest` worker are configured to export logs/traces/metrics via OTLP using standard `OTEL_*` environment variables.

- Web API: copy `server/.env.example` to `server/.env` and set `OTEL_EXPORTER_OTLP_ENDPOINT` / `OTEL_EXPORTER_OTLP_HEADERS` / `OTEL_SERVICE_NAME`.
- Azure Functions (local): set the same keys in `workers/function.ingest/local.settings.json` under `Values`.

### Auth Configuration

We use OIDC with Microsoft Entra ID (Azure AD) for authentication. The auth flow doesn't use any secrets and the settings in `appsettings.*.json` are sufficient for local development.

When you are ready to get your own, go to [Microsoft Entra ID](https://entra.microsoft.com/) and create a new application registration. Set the redirect url to `http://localhost:5166/signin-oidc` and check the box for "ID tokens".

You might also want to set the publisher domain to ucdavis.edu and fill in the other general branding info.

### Health check

The health check endpoint (`/health`) is configured to return the status of the application and its dependencies. It includes a database health check to ensure the SQL Server connection is healthy. See [Health Checks](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/health-checks?view=aspnetcore-9.0#entity-framework-core-dbcontext-probe).

## OpenDataLoader Tagged PDF Worker

This repo includes an OpenDataLoader worker at `workers/opendataloader.api/`. The project name is legacy; the
production entrypoint is now a queue worker, not a public HTTP API.

- The worker reads `AutotagJobMessage` bodies from the `autotag-odl` Service Bus queue.
- It downloads the source PDF from Blob Storage, runs `opendataloader-pdf`, uploads the tagged PDF/report artifacts,
  and sends a `FinalizePdfMessage` to `pdf-finalize`.
- The ingest Function App still owns intake, remediation/finalization, report persistence, and DB status updates.

The worker passes `--reading-order off` to skip ODL's final XY-Cut sort, which can interleave content
across columns. ODL still analyzes layout and creates tags. This applies when ingest selects ODL;
it does not change which PDFs are selected for tagging. Reading-order errors can still remain.

Useful environment variables:

- `ServiceBus`: Service Bus connection string.
- `Storage__ConnectionString`: Blob Storage connection string.
- `ODL_AUTOTAG_QUEUE_NAME`: autotag queue name, default `autotag-odl`.
- `ODL_FINALIZE_QUEUE_NAME`: finalize queue name, default `pdf-finalize`.
- `ODL_FAILED_QUEUE_NAME`: terminal failure queue name, default `pdf-failed`.
- `ODL_PROCESS_TIMEOUT_SECONDS`: hard conversion timeout, default `210`.
- `ODL_MAX_CONCURRENT_CONVERSIONS`: conversions per worker replica, default `1`.
- `ODL_MAX_DELIVERY_COUNT`: delivery count at which the worker reports failure to ingest, default `10`.
- `ODL_COMMAND_PATH`: override the CLI path, default `opendataloader-pdf`.
- `ODL_HYBRID_URL`: optional hybrid backend URL. When set, the worker adds `--hybrid docling-fast --hybrid-url <url>`.

Run locally against real Azure queues/storage:

```bash
ServiceBus='<service-bus-connection-string>' \
Storage__ConnectionString='<storage-connection-string>' \
dotnet run --project workers/opendataloader.api
```

Run the OpenDataLoader CLI locally through Docker without installing Java/Python packages on the host:

```bash
docker build -f workers/opendataloader.api/Dockerfile -t readable-opendataloader-local:latest .

ODL_COMMAND_PATH="$PWD/tools/opendataloader-pdf-docker" \
READABLE_RUN_EXTERNAL_PDF_TESTS=1 \
dotnet test tests/server.tests/server.tests.csproj \
  --filter "FullyQualifiedName~PdfProcessorOpenDataLoaderExternalTests"
```

The wrapper script mounts only the input PDF directory and output directory into the container, then runs
`opendataloader-pdf` from the worker image.

The external suite processes both `forms.pdf` and `untagged.pdf` through real ODL and Adobe checks.
It verifies page text, page counts, tags, titles, and form-field associations. Adobe credentials are
loaded from `server/.env`; tests are reported as skipped unless `READABLE_RUN_EXTERNAL_PDF_TESTS=1`.
Set `READABLE_RUN_EXTERNAL_AI_TESTS=1` as well to use configured OpenAI title and alt-text services
instead of deterministic fakes. This makes real API calls. Set `READABLE_EXTERNAL_PDF_ARTIFACT_DIR`
to an output directory to retain the remediated PDFs and before/after Adobe reports for inspection.

See [dependency update validation](docs/dependency-update-validation.md) for the September 2026 results.

## Development

### Backend Development

The backend is configured with hot reload via `dotnet watch`. Any changes to C# files will automatically restart the server.

### Frontend Development

The frontend uses Vite's hot module replacement (HMR). Changes to React components, TypeScript files, and CSS will be reflected immediately.

### Authentication Flow

1. Frontend routes requiring authentication redirect to the backend's login endpoint
2. Backend handles OIDC flow with Microsoft Entra ID
3. Upon successful authentication, a same-site cookie is set
4. Frontend API calls automatically include the authentication cookie
5. Backend validates the cookie for protected endpoints

## Testing

### Client tests

- Run `cd client && npm test` to execute the Vitest suite once.
- Use `npm run test:watch` inside `client/` for red/green feedback while you work.
- Tests run against a jsdom environment with Testing Library so you do not need the backend running.

### Server tests

- Run `dotnet test` from the repository root to execute the .NET test project included in `app.sln`.
- Alternatively, target the project directly with `dotnet test tests/server.tests/server.tests.csproj`.
- Database tests use EF Core's in-memory provider (see `tests/server.tests/TestDbContextFactory.cs`). The [migration compatibility test](tests/server.tests/Data/MigrationCompatibilityTests.cs) uses the SQL Server provider to compare the model with the latest migration without connecting to a database. Neither requires a SQL Server instance.
- PDF remediation tests live under `tests/server.tests/Integration/Remediate/` and may use PDFs from `tests/server.tests/Fixtures/pdfs/` or generate simple PDFs on the fly.

## Updating Dependencies

### Client

- JavaScript/TypeScript packages: run `npm outdated` at the repository root and inside `client/` to see what can be updated. Use `npm update` in each location for compatible updates, or `npm install <package>@latest` when you need to jump to a new major version.
- After updating Node packages, reinstall if needed (`npm install`, `cd client && npm install`) and rerun key checks like `npm run lint`, `cd client && npm test`, and `dotnet test`.

### Server

Use the repository's pinned dotnet-outdated tool to check .NET dependencies.
Its local tool manifest enables runtime roll-forward so it can run with only
the .NET 10 SDK installed.

Restore and run it from the repository root:

```
dotnet tool restore
dotnet tool run dotnet-outdated
```

and it'll show you a nice table of what can be updated. Be careful when updating major versions, especially with packages that are pinned to the .net version.

You can update individual packages or you can use the `--upgrade` flag to update all at once. Here's a nice way to do it and only update minor/patch versions:

```
dotnet tool run dotnet-outdated --upgrade --version-lock Major
```

When updating `Microsoft.EntityFrameworkCore.Design` in [server/server.csproj](server/server.csproj), update the local EF tool to the same version with `dotnet tool update dotnet-ef --local --version <package-version>`. This records the tool version in [.config/dotnet-tools.json](.config/dotnet-tools.json) for everyone to use.

And as always, after updating dependencies, make sure to run `dotnet build` and `dotnet test` to verify everything is working.

## Project Structure

```
├── client/ # React frontend
│   ├── src/
│   │   ├── routes/ # TanStack Router routes
│   │   ├── queries/ # TanStack Query hooks
│   │   ├── lib/ # API client and utilities
│   │   └── shared/ # Shared components
│   ├── package.json
│   └── vite.config.ts
├── server/ # .NET backend
│   ├── Controllers/ # API controllers
│   ├── Helpers/ # Utility classes
│   ├── Properties/ # Launch settings
│   ├── Program.cs # Application entry point
│   └── server.csproj
├── package.json # Root package.json with start script
├── workers/ # Background and standalone worker services
└── app.sln # Visual Studio solution file
```

## Available Scripts

### Root Level

- `npm start` - Starts both backend and frontend with hot reload

### Client Directory

- `npm run dev` - Start Vite development server
- `npm run build` - Build for production
- `npm run lint` - Run ESLint
- `npm run preview` - Preview production build
- `npm test` - Run tests

### Server Directory

- `dotnet run` - Start the .NET application
- `dotnet watch` - Start with hot reload
- `dotnet build` - Build the application
- `dotnet test` - Run tests
