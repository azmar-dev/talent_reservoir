# Home

Your starting point: search, how much is arriving, the open jobs and, for Admins, the health of the system.

Hiring managers see only their own jobs here.

## What these numbers mean {#counts}

| Number | Meaning |
|---|---|
| **Received (24 h)** / **Received (7 days)** | Applications received in the last day / week. A CV sent for two jobs counts twice. |
| **Unassigned CVs** | CVs whose email named no job. Highlighted when there are some: click to open the inbox and assign them. |
| **Candidates** | People in the reservoir (duplicates merged). |
| **Pipeline** | Background steps waiting or running, or, when shown in red, steps that failed and need attention (Admin → **Pipeline**). |

## Open jobs {#openJobs}

Open jobs, the ones closing soonest first:

| Column | Meaning |
|---|---|
| **Applicants** | All applications to the job. |
| **New** | Applications in the *New* stage, not looked at yet. |
| **Suggestions** | Stage suggestions from hiring managers, waiting for a recruiter. |
| **Closes** | The closing date, if set. |

Click a job to open it.

## System status {#status}

The live state of every service, refreshed every 5 seconds (Admins only).

| Service | What it does | If it is not healthy |
|---|---|---|
| **PostgreSQL** (database) | Stores everything. | Nothing works; contact the server administrator. |
| **Meilisearch** (search) | Fast candidate search. | Search is unavailable; data is safe. |
| **Garage** (file storage) | Stores CV files. | CVs cannot be viewed or processed. |
| **Worker** (background jobs) | Reads mail and runs the pipeline. | New CVs stop arriving until it is back; nothing is lost. |
| **ClamAV** (virus scanner) | Scans every file. | Files wait in quarantine. |
| **Extractor** (document sandbox) | Reads files safely. | Files wait after scanning. |
| **AI provider** | Profiles and scores. | AI steps wait; see Admin → **AI**. |

**Degraded** means it works but slowly or partly; **Unhealthy** means it is not working. Work waits and resumes by itself when the service is back.
