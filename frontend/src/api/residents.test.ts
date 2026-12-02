import { beforeEach, describe, expect, it, vi } from "vitest";
import { clearCsrfToken } from "./client";
import {
  createResident,
  deactivateResident,
  fetchApartments,
  fetchResidents,
  updateResident,
} from "./residents";

const fetchMock = vi.fn<typeof fetch>();
const residentDto = {
  id: "30000000-0000-0000-0000-000000000001",
  firstName: "Maria",
  lastName: "Popescu",
  email: "maria@example.test",
  apartmentId: "20000000-0000-0000-0000-000000000001",
  apartment: "12",
  role: "Resident",
  isActive: true,
};

function json(status: number, value: unknown): Response {
  return new Response(JSON.stringify(value), {
    status,
    headers: { "Content-Type": "application/json" },
  });
}

beforeEach(() => {
  clearCsrfToken();
  fetchMock.mockReset();
  vi.stubGlobal("fetch", fetchMock);
});

describe("resident API", () => {
  it("maps complete resident DTOs and fetches apartment options", async () => {
    fetchMock
      .mockResolvedValueOnce(json(200, [residentDto]))
      .mockResolvedValueOnce(
        json(200, [
          {
            id: residentDto.apartmentId,
            apartment: "12",
            building: "Bloc A",
          },
        ]),
      );

    const residents = await fetchResidents();
    const apartments = await fetchApartments();

    expect(residents[0]).toEqual({
      ...residentDto,
      name: "Maria Popescu",
      status: "Activ",
    });
    expect(apartments).toEqual([
      { id: residentDto.apartmentId, apartment: "12", building: "Bloc A" },
    ]);
  });

  it("uses the shared CSRF client for create, update, and deactivate", async () => {
    fetchMock.mockImplementation(async (input, init) => {
      if (String(input) === "/api/auth/csrf") {
        return json(200, { token: "csrf-token" });
      }
      if (init?.method === "DELETE") return new Response(null, { status: 204 });
      return json(200, residentDto);
    });
    const createInput = {
      firstName: "Maria",
      lastName: "Popescu",
      email: "maria@example.test",
      apartmentId: residentDto.apartmentId,
      temporaryPassword: "TemporaryPass123!",
      confirmPassword: "TemporaryPass123!",
    };
    const updateInput = {
      firstName: "Maria",
      lastName: "Popescu",
      email: "maria@example.test",
      apartmentId: residentDto.apartmentId,
      isActive: false,
    };

    await createResident(createInput);
    await updateResident(residentDto.id, updateInput);
    await deactivateResident(residentDto.id);

    const mutations = fetchMock.mock.calls.filter(
      ([input]) => String(input) !== "/api/auth/csrf",
    );
    expect(mutations.map(([input, init]) => [String(input), init?.method])).toEqual([
      ["/api/residents", "POST"],
      [`/api/residents/${residentDto.id}`, "PUT"],
      [`/api/residents/${residentDto.id}`, "DELETE"],
    ]);
    for (const [, init] of mutations) {
      expect(new Headers(init?.headers).get("X-CSRF-TOKEN")).toBe("csrf-token");
    }
  });

  it("rejects a malformed apartments response before the dialog can render it", async () => {
    fetchMock.mockResolvedValue(
      new Response(null, {
        status: 200,
        headers: { "Content-Type": "application/json" },
      }),
    );

    await expect(fetchApartments()).rejects.toMatchObject({
      status: 502,
      code: "INVALID_RESPONSE",
    });
  });
});
