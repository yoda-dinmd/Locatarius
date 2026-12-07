import { ApiError, apiRequest } from "./client";

export type Resident = {
  id: string;
  firstName: string;
  lastName: string;
  email: string;
  apartmentId: string;
  apartment: string;
  role: "Resident";
  isActive: boolean;
  name: string;
  status: "Activ" | "Inactiv";
};

export type ApartmentOption = {
  id: string;
  apartment: string;
  building: string;
};

export type CreateResidentInput = {
  firstName: string;
  lastName: string;
  email: string;
  apartmentId: string;
  temporaryPassword: string;
  confirmPassword: string;
};

export type UpdateResidentInput = {
  firstName: string;
  lastName: string;
  email: string;
  apartmentId: string;
  isActive: boolean;
};

type ResidentDto = Omit<Resident, "name" | "status">;

function toResident(dto: ResidentDto): Resident {
  return {
    ...dto,
    name: `${dto.firstName} ${dto.lastName}`,
    status: dto.isActive ? "Activ" : "Inactiv",
  };
}

function requireArray<T>(value: unknown): T[] {
  if (!Array.isArray(value)) {
    throw new ApiError(
      502,
      "INVALID_RESPONSE",
      "The server returned an invalid response.",
    );
  }
  return value as T[];
}

export async function fetchResidents(signal?: AbortSignal): Promise<Resident[]> {
  const response = await apiRequest<unknown>("/api/residents", { signal });
  return requireArray<ResidentDto>(response).map(toResident);
}

export async function fetchApartments(
  signal?: AbortSignal,
): Promise<ApartmentOption[]> {
  const response = await apiRequest<unknown>("/api/apartments", { signal });
  return requireArray<ApartmentOption>(response);
}

export async function createResident(input: CreateResidentInput): Promise<Resident> {
  const resident = await apiRequest<ResidentDto>("/api/residents", {
    method: "POST",
    body: input,
  });
  return toResident(resident);
}

export async function updateResident(
  id: string,
  input: UpdateResidentInput,
): Promise<Resident> {
  const resident = await apiRequest<ResidentDto>(`/api/residents/${id}`, {
    method: "PUT",
    body: input,
  });
  return toResident(resident);
}

export function deactivateResident(id: string): Promise<void> {
  return apiRequest<void>(`/api/residents/${id}`, { method: "DELETE" });
}
