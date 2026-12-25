# Disney World dining vote

A small mobile web app for a large party: everyone enters their name and trip dates, votes on
restaurants (**Want** or **Must**), and the plan arranges meals by date and flags what can't work.
It is separate from Yaparr and has no dependencies beyond Node 18 or newer.

## Run

```sh
cd disney-dining
PARTY_CODE=pick-something node server.js      # http://localhost:3000
npm test
```

Or with Docker:

```sh
docker build -t disney-dining .
docker run -d -p 3000:3000 -e PARTY_CODE=pick-something -v dining:/data --restart unless-stopped disney-dining
```

Phones on the same Wi-Fi can use `http://<computer's address>:3000`. For family elsewhere, host it
somewhere with a persistent disk, or put it behind a tunnel, and use HTTPS: over plain HTTP the
party code travels unprotected.

Settings: `PORT` (3000), `DATA_FILE` (`data/party.json`, back this up), `PARTY_CODE` (none: anyone
with the address can edit).

## How the plan works

- Each person gets as many of their **Must** picks as their dates allow, then as many **Want**
  picks. A test checks this against every possible arrangement on random small parties.
- Within that, people are seated together as much as the planner can manage. This part is a good
  guess, not a proven best.
- One sit-down per meal per person, up to the daily limit, and no restaurant twice.
- **Red** alerts: a must-do that cannot fit. **Yellow**: people who want the same place but can't
  all go together. **Blue**: wants that didn't fit.

## Limits

- It doesn't check real reservation availability, table sizes or which park you're in that day.
  It favours meals in the same area on the same day, but may still suggest two parks.
- The plan is recalculated after every vote, so vote first and book afterwards.
- No logins: anyone in the party can edit anyone's votes.
- The restaurant list is in `restaurants.js`. Check Disney's site for meal times and closures.
