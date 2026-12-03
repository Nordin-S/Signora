import { describe, expect, it } from 'vitest'
import { MediaError } from './mediaApi'
import { uploadErrorMessage } from './uploads'

describe('uploadErrorMessage', () => {
  it('says the storage did not answer, without asking for the whole file again', () => {
    const message = uploadErrorMessage(new MediaError(503, { status: 503, code: 'storage_unavailable' }))

    expect(message).toMatch(/file storage did not answer/)
    expect(message).not.toMatch(/upload/i)
  })
})
